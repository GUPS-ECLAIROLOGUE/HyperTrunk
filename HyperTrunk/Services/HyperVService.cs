using System;
using System.Collections.Generic;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using HyperTrunk.Logging;
using HyperTrunk.Models;
using ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy;
using LogLevel = HyperTrunk.Logging.LogLevel;

namespace HyperTrunk.Services
{
    // Remplace l'ancien PowerShellService : au lieu d'ouvrir un powershell.exe séparé
    // et de lui envoyer du texte, on héberge PowerShell directement dans le processus
    // de l'application et on appelle les cmdlets Hyper-V avec de vrais paramètres
    // (AddParameter), pas du texte interpolé dans un script. Un seul "Runspace" est
    // réutilisé pour toute la session, protégé par un sémaphore pour qu'une seule
    // commande s'exécute à la fois.
    public class HyperVService : IHyperVService, IDisposable
    {
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(45);

        // Lier (ou délier) un vSwitch à une carte physique réelle peut prendre nettement
        // plus longtemps qu'une opération sur un adaptateur virtuel - Windows doit
        // réinstaller le pilote du commutateur virtuel étendu sur la carte, ce qui est
        // connu pour être lent sur certains chipsets (notamment les cartes "Killer").
        private static readonly TimeSpan SwitchBindTimeout = TimeSpan.FromSeconds(120);

        private readonly ILogger _logger;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private Runspace? _runspace;

        public HyperVService(ILogger logger)
        {
            _logger = logger;
        }

        public async Task InitializeAsync(CancellationToken ct = default)
        {
            try
            {
                await ImportModuleAsync("Hyper-V", ct).ConfigureAwait(false);
                await ImportModuleAsync("NetAdapter", ct).ConfigureAwait(false);
                await ImportModuleAsync("NetTCPIP", ct).ConfigureAwait(false);
            }
            catch (HyperVOperationException ex)
            {
                throw new HyperVOperationException(
                    "Unable to load the Hyper-V/networking PowerShell modules. " +
                    "Make sure Hyper-V is installed on this computer.",
                    ex.PowerShellErrors, ex.IsTimeout, ex);
            }
        }

        private Task ImportModuleAsync(string moduleName, CancellationToken ct) =>
            ExecuteAsync(ps => ps.AddCommand("Import-Module")
                    .AddParameter("Name", moduleName)
                    .AddParameter("ErrorAction", "Stop"),
                WriteTimeout, ct);

        public async Task<bool> IsHyperVEnabledAsync(CancellationToken ct = default)
        {
            var results = await ExecuteAsync(ps => ps.AddCommand("Get-WindowsOptionalFeature")
                    .AddParameter("FeatureName", "Microsoft-Hyper-V-All")
                    .AddParameter("Online", true),
                ReadTimeout, ct).ConfigureAwait(false);

            string? state = results.FirstOrDefault()?.Properties["State"]?.Value?.ToString();
            return string.Equals(state, "Enabled", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<IReadOnlyList<PhysicalAdapterInfo>> GetPhysicalAdaptersAsync(CancellationToken ct = default)
        {
            var adapterResults = await ExecuteAsync(
                ps => ps.AddCommand("Get-NetAdapter"),
                ReadTimeout, ct).ConfigureAwait(false);

            var switchResults = await ExecuteAsync(
                ps => ps.AddCommand("Get-VMSwitch"),
                ReadTimeout, ct).ConfigureAwait(false);

            // Description de la carte liée -> noms des switches qui l'utilisent.
            var switchNamesByAdapter = switchResults
                .Select(o => (
                    Description: o.Properties["NetAdapterInterfaceDescription"]?.Value?.ToString(),
                    Name: o.Properties["Name"]?.Value?.ToString() ?? string.Empty))
                .Where(s => !string.IsNullOrWhiteSpace(s.Description))
                .ToLookup(s => s.Description!, s => s.Name);

            var result = new List<PhysicalAdapterInfo>();

            foreach (var adapter in adapterResults)
            {
                // Propriétés déclarées par le pilote, indépendantes du nom et de la langue :
                // HardwareInterface écarte vEthernet, VPN, miniports, débogueur noyau... et
                // NdisPhysicalMedium = 14 (802.3) écarte Wi-Fi, Bluetooth, bouclage, WWAN.
                bool isHardware = string.Equals(adapter.Properties["HardwareInterface"]?.Value?.ToString(), "True", StringComparison.OrdinalIgnoreCase);
                bool isEthernet = adapter.Properties["NdisPhysicalMedium"]?.Value?.ToString() == "14";
                if (!isHardware || !isEthernet)
                    continue;

                string? name = adapter.Properties["Name"]?.Value?.ToString();
                string? description = adapter.Properties["InterfaceDescription"]?.Value?.ToString();
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(description))
                    continue;

                result.Add(new PhysicalAdapterInfo
                {
                    Name = name,
                    Description = description,
                    HasSwitch = switchNamesByAdapter.Contains(description),
                    HasHyperTrunkSwitch = switchNamesByAdapter[description]
                        .Any(n => n.StartsWith(VSwitchNaming.Prefix, StringComparison.OrdinalIgnoreCase))
                });
            }

            LogList($"{result.Count} network adapter(s) found:", result.Select(a => $"{a.Name} — {a.Description}"));

            return result;
        }

        // Affiche chaque élément sur sa propre ligne de journal, plutôt qu'une seule
        // ligne à rallonge - plus lisible dans la console et le fichier de log.
        private void LogList(string header, IEnumerable<string> items)
        {
            _logger.Log(LogLevel.Debug, header);
            foreach (string item in items)
                _logger.Log(LogLevel.Debug, "   - " + item);
        }

        public async Task CreateSwitchAsync(string adapterName, CancellationToken ct = default)
        {
            string switchName = VSwitchNaming.ForAdapter(adapterName);

            // Un seul vSwitch HyperTrunk à la fois : la liste des VLANs agrège tous les
            // switches "HyperTrunk_*", et un second switch sur une autre carte mélangerait
            // les VLANs des deux sans qu'on sache lequel est sur quelle carte. On interroge
            // Hyper-V directement (plutôt que HasSwitch côté interface) pour aussi bloquer un
            // switch orphelin non lié à une carte (cf. plantage pilote Killer), et un switch
            // portant déjà le même nom - New-VMSwitch accepterait de créer un doublon.
            var switchResults = await ExecuteAsync(
                ps => ps.AddCommand("Get-VMSwitch"),
                ReadTimeout, ct).ConfigureAwait(false);

            string? existingSwitch = switchResults
                .Select(o => o.Properties["Name"]?.Value?.ToString())
                .FirstOrDefault(n => n is not null && n.StartsWith(VSwitchNaming.Prefix, StringComparison.OrdinalIgnoreCase));

            if (existingSwitch is not null)
            {
                throw new HyperVOperationException(
                    $"A HyperTrunk vSwitch already exists (\"{existingSwitch}\"). " +
                    "Only one vSwitch can be managed at a time: remove it before creating a new one.");
            }

            await ExecuteAsync(ps => ps.AddCommand("New-VMSwitch")
                    .AddParameter("Name", switchName)
                    .AddParameter("NetAdapterName", adapterName)
                    .AddParameter("AllowManagementOS", true),
                SwitchBindTimeout, ct).ConfigureAwait(false);
        }

        public Task DeleteSwitchAsync(string adapterName, CancellationToken ct = default)
        {
            string switchName = VSwitchNaming.ForAdapter(adapterName);
            return ExecuteAsync(ps => ps.AddCommand("Remove-VMSwitch")
                    .AddParameter("Name", switchName)
                    .AddParameter("Force", true),
                SwitchBindTimeout, ct);
        }

        public async Task<IReadOnlyList<VlanItem>> GetVlansAsync(CancellationToken ct = default)
        {
            // Deux allers-retours au total, quel que soit le nombre de VLANs configurés
            // (avant : 1 + 2×N allers-retours, un par VLAN, pour récupérer IP/masque).
            var vlanResults = await ExecuteAsync(
                ps => ps.AddCommand("Get-VMNetworkAdapterVlan").AddParameter("ManagementOS", true),
                ReadTimeout, ct).ConfigureAwait(false);

            var ipResults = await ExecuteAsync(
                ps => ps.AddCommand("Get-NetIPAddress")
                    .AddParameter("AddressFamily", AddressFamily.InterNetwork)
                    .AddParameter("ErrorAction", "Ignore"),
                ReadTimeout, ct).ConfigureAwait(false);

            // Get-NetIPAddress renvoie PrefixOrigin comme le code CIM numérique brut ("1" pour
            // Manual, "2" WellKnown, "3" Dhcp, ...) quand on le lit via .Properties[...].Value
            // depuis l'API .NET hébergée - PowerShell ne traduit "Manual" en texte que via son
            // formateur de console interactive, jamais atteint ici. Comparer à la chaîne
            // "Manual" ne matchait donc jamais, et c'est ce qui faisait disparaître les IP du
            // tableau des VLAN même une fois correctement configurées (confirmé via un log de
            // diagnostic montrant prefixOrigin=[1] pour une IP qu'on savait manuelle).
            const string ManualPrefixOriginCode = "1";
            var manualIpByAlias = ipResults
                .Where(o => string.Equals(o.Properties["PrefixOrigin"]?.Value?.ToString(), ManualPrefixOriginCode, StringComparison.Ordinal))
                .GroupBy(o => o.Properties["InterfaceAlias"]?.Value?.ToString() ?? string.Empty)
                .ToDictionary(g => g.Key, g => g.First());

            var result = new List<VlanItem>();

            foreach (var vlanObj in vlanResults)
            {
                // "as PSObject" échoue toujours ici : .Value renvoie l'objet .NET brut
                // (Microsoft.HyperV.PowerShell.VMInternalNetworkAdapter), qui n'hérite PAS
                // de PSObject - contrairement à vlanObj lui-même, auto-enveloppé parce qu'il
                // sort directement du pipeline PowerShell. Il faut l'envelopper explicitement
                // avec AsPSObject pour pouvoir lire ses propriétés via .Properties[...].
                object? parentAdapterRaw = vlanObj.Properties["ParentAdapter"]?.Value;
                PSObject? parentAdapter = parentAdapterRaw is null ? null : PSObject.AsPSObject(parentAdapterRaw);
                string? name = parentAdapter?.Properties["Name"]?.Value?.ToString();
                string? switchName = parentAdapter?.Properties["SwitchName"]?.Value?.ToString();
                string? operationMode = vlanObj.Properties["OperationMode"]?.Value?.ToString();

                if (string.IsNullOrWhiteSpace(name)) continue;

                // Ne garder que les adaptateurs sur un switch géré par HyperTrunk (pas le
                // "Default Switch" intégré à Windows), et exclure le vNIC de management que
                // Hyper-V crée automatiquement pour le switch lui-même (son Name == le nom du
                // switch) - ce n'est pas un VLAN créé via "Add VLAN", il est Untagged par
                // défaut comme n'importe quel VLAN 1 et serait sinon confondu avec un vrai VLAN.
                if (string.IsNullOrWhiteSpace(switchName) ||
                    !switchName.StartsWith(VSwitchNaming.Prefix, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, switchName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int vlanId;
                bool isUntagged = string.Equals(operationMode, "Untagged", StringComparison.OrdinalIgnoreCase);
                if (isUntagged)
                {
                    // Le VLAN 1 untagged (management) est créé en mode "Untagged" par
                    // CreateVlanAsync, pas "Access" - AccessVlanId y vaut toujours 0 dans ce
                    // mode, ce qui le ferait disparaître de la liste si on se basait dessus
                    // comme pour les autres VLANs. (Le VLAN 1 taggé, lui, est en mode Access
                    // avec AccessVlanId = 1 et passe par la branche normale.)
                    vlanId = 1;
                }
                else
                {
                    object? vlanIdRaw = vlanObj.Properties["AccessVlanId"]?.Value;
                    if (vlanIdRaw is null || !int.TryParse(vlanIdRaw.ToString(), out vlanId) || vlanId == 0) continue;
                }

                string ip = string.Empty;
                string mask = string.Empty;
                string alias = $"vEthernet ({name})";

                if (manualIpByAlias.TryGetValue(alias, out var ipObj))
                {
                    ip = ipObj.Properties["IPAddress"]?.Value?.ToString() ?? string.Empty;
                    if (int.TryParse(ipObj.Properties["PrefixLength"]?.Value?.ToString(), out int prefix))
                        mask = IpUtils.PrefixLengthToMask(prefix);
                }

                result.Add(new VlanItem { Name = name!, VlanId = vlanId, IsUntagged = isUntagged, IpAddress = ip, SubnetMask = mask });
            }

            return result.OrderBy(v => v.VlanId).ToList();
        }

        public async Task CreateVlanAsync(string switchName, string vlanName, int vlanId, bool untagged, CancellationToken ct = default)
        {
            await ExecuteAsync(ps => ps.AddCommand("Add-VMNetworkAdapter")
                    .AddParameter("ManagementOS", true)
                    .AddParameter("Name", vlanName)
                    .AddParameter("SwitchName", switchName),
                WriteTimeout, ct).ConfigureAwait(false);

            if (untagged)
            {
                await ExecuteAsync(ps => ps.AddCommand("Set-VMNetworkAdapterVlan")
                        .AddParameter("ManagementOS", true)
                        .AddParameter("VMNetworkAdapterName", vlanName)
                        .AddParameter("Untagged", true),
                    WriteTimeout, ct).ConfigureAwait(false);
            }
            else
            {
                await ExecuteAsync(ps => ps.AddCommand("Set-VMNetworkAdapterVlan")
                        .AddParameter("ManagementOS", true)
                        .AddParameter("VMNetworkAdapterName", vlanName)
                        .AddParameter("Access", true)
                        .AddParameter("VlanId", vlanId),
                    WriteTimeout, ct).ConfigureAwait(false);
            }
        }

        public Task DeleteVlanAsync(string vlanName, CancellationToken ct = default)
        {
            return ExecuteAsync(ps => ps.AddCommand("Remove-VMNetworkAdapter")
                    .AddParameter("ManagementOS", true)
                    .AddParameter("Name", vlanName),
                WriteTimeout, ct);
        }

        public async Task ConfigureIpAsync(string vlanName, string ipAddress, string subnetMask, bool removeExisting = true, CancellationToken ct = default)
        {
            string alias = $"vEthernet ({vlanName})";
            string normalizedIp = IpUtils.NormalizeIp(ipAddress);
            int prefixLength = IpUtils.MaskToPrefixLength(subnetMask);

            (string interfaceGuid, int interfaceIndex) = await GetAdapterIdentityAsync(alias, ct).ConfigureAwait(false);

            // L'ancienne version de l'app (avant la refonte) désactivait le DHCP en écrivant
            // directement la clé de registre EnableDHCP, plutôt qu'en appelant
            // Set-NetIPInterface -Dhcp Disabled - et ça marchait de façon fiable. On a
            // confirmé pourquoi : Set-NetIPInterface passe par le provider CIM/CDXML, dont
            // l'état "ActiveStore" met parfois plusieurs secondes à se synchroniser juste
            // après la création de l'adaptateur vEthernet, ce qui faisait échouer
            // New-NetIPAddress avec "Inconsistent parameters PolicyStore PersistentStore and
            // Dhcp Enabled" alors même que Set-NetIPInterface avait rapporté un succès.
            // Écrire directement la clé de registre applique le changement immédiatement,
            // sans passer par cette couche intermédiaire.
            string registryPath = $@"HKLM:\SYSTEM\CurrentControlSet\services\Tcpip\Parameters\Interfaces\{interfaceGuid}";
            await ExecuteAsync(ps => ps.AddCommand("Set-ItemProperty")
                    .AddParameter("Path", registryPath)
                    .AddParameter("Name", "EnableDHCP")
                    .AddParameter("Value", 0),
                WriteTimeout, ct).ConfigureAwait(false);

            // Remove-NetIPAddress lève une erreur *terminante* (CimJobException "aucun objet
            // trouvé") quand il n'y a rien à supprimer - le cas systématique sur un VLAN tout
            // juste créé (adaptateur neuf, jamais d'IP dessus). -ErrorAction ne peut rien y
            // faire (ça ne s'applique qu'aux erreurs non-terminantes), et le try/catch
            // ci-dessous absorbe bien l'exception côté C#, mais le flux d'erreur PowerShell
            // est journalisé en rouge dans la console *avant* d'être attrapé - un message
            // trompeur à chaque création alors que tout se passe normalement. On ne tente donc
            // cette suppression que lors d'une édition (removeExisting = true), où
            // l'adaptateur peut réellement avoir une IP existante à remplacer.
            if (removeExisting)
            {
                try
                {
                    await ExecuteAsync(ps => ps.AddCommand("Remove-NetIPAddress")
                            .AddParameter("InterfaceIndex", interfaceIndex)
                            .AddParameter("AddressFamily", "IPv4")
                            .AddParameter("Confirm", false),
                        WriteTimeout, ct).ConfigureAwait(false);
                }
                catch (HyperVOperationException)
                {
                }
            }

            await ExecuteAsync(ps => ps.AddCommand("New-NetIPAddress")
                    .AddParameter("InterfaceIndex", interfaceIndex)
                    .AddParameter("AddressFamily", "IPv4")
                    .AddParameter("IPAddress", normalizedIp)
                    .AddParameter("PrefixLength", prefixLength),
                WriteTimeout, ct).ConfigureAwait(false);
        }

        private async Task<(string InterfaceGuid, int InterfaceIndex)> GetAdapterIdentityAsync(string alias, CancellationToken ct)
        {
            List<PSObject> results = await ExecuteAsync(ps => ps.AddCommand("Get-NetAdapter")
                    .AddParameter("Name", alias),
                ReadTimeout, ct).ConfigureAwait(false);

            PSObject adapter = results.FirstOrDefault()
                ?? throw new HyperVOperationException($"Network adapter not found: {alias}.");

            string? guid = adapter.Properties["InterfaceGuid"]?.Value?.ToString();
            object? indexRaw = adapter.Properties["InterfaceIndex"]?.Value;

            if (string.IsNullOrWhiteSpace(guid) || indexRaw is null || !int.TryParse(indexRaw.ToString(), out int index))
            {
                throw new HyperVOperationException($"Unable to read the adapter GUID/index: {alias}.");
            }

            return (guid, index);
        }

        // =============================================
        // MÉCANIQUE INTERNE
        // =============================================

        private async Task<List<PSObject>> ExecuteAsync(Action<PowerShell> configure, TimeSpan timeout, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    EnsureRunspaceOpen();

                    using PowerShell ps = PowerShell.Create();
                    ps.Runspace = _runspace;
                    configure(ps);

                    // Ligne vide avant chaque commande : sépare visuellement le bloc
                    // "commande + sa réponse" du précédent dans la console.
                    _logger.Log(LogLevel.Debug, string.Empty);

                    // Affiche la commande complète avec ses paramètres, comme si elle avait
                    // été tapée à la main dans un terminal (avant : seulement le nom de la
                    // cmdlet, sans les paramètres, via Command.CommandText).
                    _logger.Log(LogLevel.Debug, FormatCommandLine(ps), isCommand: true);

                    return InvokeWithTimeout(ps, timeout);
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private List<PSObject> InvokeWithTimeout(PowerShell ps, TimeSpan timeout)
        {
            var output = new PSDataCollection<PSObject>();
            IAsyncResult asyncResult = ps.BeginInvoke<PSObject, PSObject>(null, output);

            bool completed = asyncResult.AsyncWaitHandle.WaitOne(timeout);
            if (!completed)
            {
                ps.Stop();
                throw new HyperVOperationException(
                    $"The Hyper-V operation timed out ({timeout.TotalSeconds:0}s).",
                    isTimeout: true);
            }

            try
            {
                ps.EndInvoke(asyncResult);
            }
            catch (Exception ex) when (ex is not HyperVOperationException)
            {
                // Certaines erreurs (ex: Import-Module -ErrorAction Stop sur un module
                // absent) sont converties par PowerShell en exception directement levée
                // par EndInvoke (ActionPreferenceStopException), plutôt que remontées via
                // ps.Streams.Error/ps.HadErrors ci-dessous. Sans ce bloc, ce genre d'erreur
                // n'est jamais transformé en HyperVOperationException et remonte telle
                // quelle jusqu'à l'appelant, qui ne s'y attend pas.
                var errors = ps.Streams.Error
                    .Select(e => e.Exception?.Message ?? e.ToString())
                    .ToList();

                foreach (string err in errors)
                    _logger.Log(LogLevel.Error, err);

                throw new HyperVOperationException(
                    errors.FirstOrDefault() ?? ex.Message, errors, isTimeout: false, ex);
            }

            if (ps.HadErrors)
            {
                var errors = ps.Streams.Error
                    .Select(e => e.Exception?.Message ?? e.ToString())
                    .ToList();

                foreach (string err in errors)
                    _logger.Log(LogLevel.Error, err);

                throw new HyperVOperationException(
                    errors.FirstOrDefault() ?? "A Hyper-V command failed.",
                    errors);
            }

            LogOutput(output);

            return output.ToList();
        }

        // Affiche la réponse de PowerShell dans la console, comme le ferait le terminal
        // interactif quand une commande produit un résultat (rien si la commande n'en
        // produit pas - Set-ItemProperty, Add-VMNetworkAdapter, etc. n'affichent
        // normalement rien non plus dans un vrai terminal).
        private void LogOutput(ICollection<PSObject> output)
        {
            if (output.Count == 0) return;

            using PowerShell formatter = PowerShell.Create();
            formatter.Runspace = _runspace;
            formatter.AddCommand("Out-String").AddParameter("Width", 200);

            var input = new PSDataCollection<PSObject>();
            foreach (PSObject o in output) input.Add(o);
            input.Complete();

            string formatted = string.Concat(formatter.Invoke<string>(input));

            // Out-String sépare chaque objet par une ligne vide dans les vues "liste" (ex :
            // Format-List, utilisée automatiquement quand il y a trop de propriétés pour un
            // tableau) - on la garde, ça sépare visuellement chaque carte réseau/VLAN dans la
            // console. On retire seulement les lignes vides parasites en tête et en fin de
            // sortie, qui n'apportent rien.
            List<string> lines = formatted.Replace("\r\n", "\n").Split('\n').ToList();
            while (lines.Count > 0 && lines[0].Trim().Length == 0) lines.RemoveAt(0);
            while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);

            foreach (string line in lines)
            {
                _logger.Log(LogLevel.Debug, line);
            }
        }

        // Reconstruit la ligne de commande telle qu'on la taperait dans un terminal
        // PowerShell (cmdlet + paramètres), à partir des Command/CommandParameter internes
        // à l'API .NET - qui elle ne conserve pas de texte "source" puisque les paramètres
        // sont ajoutés via AddParameter(nom, valeur), pas par du texte.
        private static string FormatCommandLine(PowerShell ps)
        {
            return string.Join(" | ", ps.Commands.Commands.Select(FormatCommand));
        }

        private static string FormatCommand(Command command)
        {
            var parts = new List<string> { command.CommandText };

            foreach (CommandParameter p in command.Parameters)
            {
                if (p.Name is null)
                {
                    parts.Add(FormatParameterValue(p.Value));
                    continue;
                }

                if (p.Value is bool boolValue)
                {
                    // Paramètre "switch" : -Nom tel quel si vrai, -Nom:$false si explicitement
                    // désactivé (ex: Remove-NetIPAddress -Confirm false).
                    parts.Add(boolValue ? $"-{p.Name}" : $"-{p.Name}:$false");
                }
                else
                {
                    parts.Add($"-{p.Name}");
                    parts.Add(FormatParameterValue(p.Value));
                }
            }

            return string.Join(" ", parts);
        }

        private static string FormatParameterValue(object? value)
        {
            if (value is null) return "$null";
            string text = value.ToString() ?? string.Empty;
            return text.Length == 0 || text.Contains(' ') ? $"\"{text}\"" : text;
        }

        private void EnsureRunspaceOpen()
        {
            if (_runspace is not null && _runspace.RunspaceStateInfo.State == RunspaceState.Opened)
                return;

            // Certains modules Windows (NetAdapter, NetTCPIP...) sont des modules "CDXML"
            // dont le chargement est traité comme l'exécution d'un script : si la politique
            // d'exécution PowerShell de la machine est restrictive (le cas par défaut sur
            // beaucoup de PC), leur import échoue. L'ancien code contournait déjà ça en
            // lançant powershell.exe avec "-ExecutionPolicy Bypass" ; on fait l'équivalent
            // ici, mais uniquement pour cette session interne à l'application - la politique
            // d'exécution globale de la machine n'est pas modifiée.
            InitialSessionState iss = InitialSessionState.CreateDefault();
            iss.ExecutionPolicy = ExecutionPolicy.Bypass;

            _runspace?.Dispose();
            _runspace = RunspaceFactory.CreateRunspace(iss);
            _runspace.Open();
        }

        public void Dispose()
        {
            try
            {
                _runspace?.Close();
                _runspace?.Dispose();
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Warn, "Error while closing the PowerShell session: " + ex.Message);
            }

            _gate.Dispose();
        }
    }
}
