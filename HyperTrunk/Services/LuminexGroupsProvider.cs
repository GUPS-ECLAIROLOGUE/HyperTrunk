using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using HyperTrunk.Logging;
using HyperTrunk.Models;

namespace HyperTrunk.Services
{
    public interface ILuminexGroupsProvider
    {
        IReadOnlyList<LuminexGroup> GetGroups();
    }

    // Charge la liste des groupes Luminex depuis un fichier "luminex-groups.json"
    // à côté de l'exécutable, s'il existe. Sinon, utilise la liste intégrée par défaut
    // (LuminexGroups.All) - donc le logiciel fonctionne sans aucune configuration,
    // mais reste personnalisable sans recompiler.
    public class LuminexGroupsProvider : ILuminexGroupsProvider
    {
        private const string ConfigFileName = "luminex-groups.json";

        private readonly ILogger _logger;
        private IReadOnlyList<LuminexGroup>? _cached;

        public LuminexGroupsProvider(ILogger logger)
        {
            _logger = logger;
        }

        public IReadOnlyList<LuminexGroup> GetGroups()
        {
            if (_cached is not null) return _cached;

            string path = Path.Combine(AppContext.BaseDirectory, ConfigFileName);

            if (!File.Exists(path))
            {
                TryWriteDefaults(path);
                _cached = LuminexGroups.All;
                return _cached;
            }

            try
            {
                string json = File.ReadAllText(path);
                List<LuminexGroup>? groups = JsonSerializer.Deserialize<List<LuminexGroup>>(json);

                if (groups is null || groups.Count == 0)
                {
                    _logger.Log(LogLevel.Warn, $"{ConfigFileName} is empty or invalid, using default Luminex groups.");
                    _cached = LuminexGroups.All;
                }
                else
                {
                    if (TryAddTaggedVlan1(groups))
                    {
                        _logger.Log(LogLevel.Info, $"{ConfigFileName}: added the \"Manage (Tagged)\" group (VLAN 1 tagged).");
                        TryWriteGroups(path, groups);
                    }
                    _cached = groups;
                }
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Warn, $"Unable to read {ConfigFileName} ({ex.Message}), using default Luminex groups.");
                _cached = LuminexGroups.All;
            }

            return _cached;
        }

        // Migration des fichiers écrits avant l'ajout du champ "Untagged" : ils n'ont qu'une
        // entrée VLAN 1 (untagged implicite) et l'utilisateur ne verrait jamais l'option
        // VLAN 1 taggé. On rend l'entrée existante explicitement untagged et on insère juste
        // après une copie taggée - le reste du fichier (groupes perso) n'est pas touché.
        // Ne fait rien si le fichier a déjà un VLAN 1 taggé ou un champ Untagged explicite.
        private static bool TryAddTaggedVlan1(List<LuminexGroup> groups)
        {
            int legacyIndex = groups.FindIndex(g => g.VlanId == 1 && g.Untagged is null);
            if (legacyIndex < 0) return false;
            if (groups.Exists(g => g.VlanId == 1 && !g.IsUntagged)) return false;

            var legacy = groups[legacyIndex];
            legacy.Untagged = true;
            groups.Insert(legacyIndex + 1, new LuminexGroup
            {
                Name = "Manage (Tagged)",
                VlanId = 1,
                ColorHex = legacy.ColorHex,
                Untagged = false
            });
            return true;
        }

        private static void TryWriteDefaults(string path) => TryWriteGroups(path, LuminexGroups.All);

        private static void TryWriteGroups(string path, IReadOnlyList<LuminexGroup> groups)
        {
            try
            {
                string json = JsonSerializer.Serialize(groups, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch
            {
                // Si on ne peut pas écrire le fichier, la liste en mémoire reste utilisée
                // - ce n'est pas bloquant.
            }
        }
    }
}
