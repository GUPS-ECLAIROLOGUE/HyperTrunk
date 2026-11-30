using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using HyperTrunk.Models;
using HyperTrunk.Services;
using HyperTrunk.Tests.Fakes;

namespace HyperTrunk.Tests
{
    public class LuminexGroupsProviderTests : IDisposable
    {
        private readonly string _configPath;

        public LuminexGroupsProviderTests()
        {
            _configPath = Path.Combine(AppContext.BaseDirectory, "luminex-groups.json");
            if (File.Exists(_configPath)) File.Delete(_configPath);
        }

        public void Dispose()
        {
            if (File.Exists(_configPath)) File.Delete(_configPath);
        }

        [Fact]
        public void GetGroups_NoFile_ReturnsEmbeddedDefaults()
        {
            var provider = new LuminexGroupsProvider(new FakeLogger());

            var groups = provider.GetGroups();

            Assert.Equal(LuminexGroups.All.Count, groups.Count);
            Assert.Contains(groups, g => g.Name == "Group02" && g.VlanId == 200 && g.ColorHex == "#E80000");
        }

        [Fact]
        public void GetGroups_ValidFile_OverridesDefaults()
        {
            var custom = new List<LuminexGroup>
            {
                new() { Name = "Custom", VlanId = 42, ColorHex = "#123456" }
            };
            File.WriteAllText(_configPath, JsonSerializer.Serialize(custom));

            var provider = new LuminexGroupsProvider(new FakeLogger());
            var groups = provider.GetGroups();

            Assert.Single(groups);
            Assert.Equal("Custom", groups[0].Name);
            Assert.Equal(42, groups[0].VlanId);
        }

        [Fact]
        public void GetGroups_MalformedFile_FallsBackToDefaultsWithoutThrowing()
        {
            File.WriteAllText(_configPath, "{ ceci n'est pas du json valide");

            var logger = new FakeLogger();
            var provider = new LuminexGroupsProvider(logger);
            var groups = provider.GetGroups();

            Assert.Equal(LuminexGroups.All.Count, groups.Count);
            Assert.Contains(logger.Entries, e => e.Level == HyperTrunk.Logging.LogLevel.Warn);
        }

        [Fact]
        public void GetGroups_EmptyArrayFile_FallsBackToDefaults()
        {
            File.WriteAllText(_configPath, "[]");

            var logger = new FakeLogger();
            var provider = new LuminexGroupsProvider(logger);
            var groups = provider.GetGroups();

            Assert.Equal(LuminexGroups.All.Count, groups.Count);
        }

        [Fact]
        public void GetGroups_LegacyFileWithoutUntaggedField_AddsTaggedVlan1AndRewritesFile()
        {
            File.WriteAllText(_configPath,
                """
                [
                  { "Name": "Manage (Untagged)", "VlanId": 1, "ColorHex": "#325197" },
                  { "Name": "Audio Dante", "VlanId": 210, "ColorHex": "#00AA55" }
                ]
                """);

            var groups = new LuminexGroupsProvider(new FakeLogger()).GetGroups();

            Assert.Equal(3, groups.Count);
            Assert.True(groups[0].IsUntagged);
            Assert.Equal("Manage (Tagged)", groups[1].Name);
            Assert.Equal(1, groups[1].VlanId);
            Assert.False(groups[1].IsUntagged);
            Assert.Equal("#325197", groups[1].ColorHex);
            Assert.Equal("Audio Dante", groups[2].Name);

            // Le fichier réécrit ne doit plus déclencher la migration au prochain lancement.
            var reloaded = new LuminexGroupsProvider(new FakeLogger()).GetGroups();
            Assert.Equal(3, reloaded.Count);
        }

        [Fact]
        public void GetGroups_FileWithExplicitUntaggedField_IsNotMigrated()
        {
            File.WriteAllText(_configPath,
                """[ { "Name": "Manage", "VlanId": 1, "ColorHex": "#325197", "Untagged": true } ]""");

            var groups = new LuminexGroupsProvider(new FakeLogger()).GetGroups();

            Assert.Single(groups);
        }

        [Fact]
        public void GetGroups_FileWithoutVlan1_IsNotMigrated()
        {
            File.WriteAllText(_configPath,
                """[ { "Name": "Custom", "VlanId": 42, "ColorHex": "#123456" } ]""");

            var groups = new LuminexGroupsProvider(new FakeLogger()).GetGroups();

            Assert.Single(groups);
        }
    }
}
