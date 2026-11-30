using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace HyperTrunk.Services
{
    public record ReleaseInfo(string Tag, string Url);

    public interface IUpdateChecker
    {
        // Renvoie la dernière release GitHub si elle est plus récente que la version en
        // cours, sinon null. Ne lève jamais d'exception : pas de réseau, quota de l'API
        // dépassé ou réponse inattendue = pas de mise à jour signalée.
        Task<ReleaseInfo?> GetNewerReleaseAsync();
    }

    // Simple vérification : rien n'est téléchargé ni installé, l'utilisateur est juste
    // renvoyé vers la page de la release. Choix délibéré : une mise à jour automatique
    // ferait du compte GitHub un moyen d'exécuter du code en administrateur.
    public class UpdateChecker : IUpdateChecker
    {
        private const string LatestReleaseUrl =
            "https://api.github.com/repos/GUPS-ECLAIROLOGUE/HyperTrunk/releases/latest";

        private readonly string? _currentVersion;

        public UpdateChecker()
        {
            _currentVersion = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;
        }

        public async Task<ReleaseInfo?> GetNewerReleaseAsync()
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                // L'API GitHub refuse les requêtes sans User-Agent.
                http.DefaultRequestHeaders.UserAgent.ParseAdd("HyperTrunk");

                var release = await http.GetFromJsonAsync<GitHubRelease>(LatestReleaseUrl);
                if (release?.TagName is null || release.HtmlUrl is null) return null;

                return IsNewer(release.TagName, _currentVersion)
                    ? new ReleaseInfo(release.TagName, release.HtmlUrl)
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Les versions sont des dates : "2026.10.03" pour l'exe, "v2026.10.03" ou
        // "v2026.10.03.1" pour les tags. Seule la date est comparée, car l'exe d'une
        // release ".1" est compilé avec la même version que la release du matin : comparer
        // le suffixe lui ferait annoncer sa propre release comme une nouveauté.
        internal static bool IsNewer(string tagName, string? currentVersion)
        {
            if (currentVersion is null) return false;
            if (!Version.TryParse(tagName.TrimStart('v', 'V'), out var latest)) return false;
            if (!Version.TryParse(currentVersion, out var current)) return false;

            return new Version(latest.Major, latest.Minor, latest.Build)
                 > new Version(current.Major, current.Minor, current.Build);
        }

        private class GitHubRelease
        {
            [JsonPropertyName("tag_name")]
            public string? TagName { get; set; }

            [JsonPropertyName("html_url")]
            public string? HtmlUrl { get; set; }
        }
    }
}
