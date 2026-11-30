using System.Threading.Tasks;
using HyperTrunk.Services;
using HyperTrunk.Tests.Fakes;
using HyperTrunk.ViewModels;

namespace HyperTrunk.Tests
{
    public class UpdateCheckerTests
    {
        [Theory]
        [InlineData("v2026.12.01", "2026.10.03", true)]
        [InlineData("v2027.01.05", "2026.12.31", true)]
        [InlineData("v2026.10.03", "2026.10.03", false)]
        [InlineData("v2026.10.03.1", "2026.10.03", false)] // release ".1" du même jour : même date
        [InlineData("v2026.10.03", "2026.11.30", false)]   // build de dev plus récent que la release
        [InlineData("2026.12.01", "2026.10.03", true)]     // tag sans "v"
        [InlineData("beta", "2026.10.03", false)]
        [InlineData("v2026.12.01", null, false)]
        [InlineData("v2026.12.01", "1.0.0+abc", false)]
        public void IsNewer_ComparesReleaseDates(string tag, string? current, bool expected)
        {
            Assert.Equal(expected, UpdateChecker.IsNewer(tag, current));
        }

        [Fact]
        public async Task CheckForUpdateAsync_NewerRelease_ExposesIt()
        {
            var release = new ReleaseInfo("v2026.12.01", "https://github.com/x/y/releases/tag/v2026.12.01");
            var vm = new MainViewModel(new FakeHyperVService(), new FakeLuminexGroupsProvider(), new FakeLogger(),
                new FakeUpdateChecker(release));

            await vm.CheckForUpdateAsync();

            Assert.Equal(release, vm.NewRelease);
            Assert.True(vm.IsUpdateAvailable);
        }

        [Fact]
        public async Task CheckForUpdateAsync_NoNewerRelease_LeavesBannerHidden()
        {
            var vm = new MainViewModel(new FakeHyperVService(), new FakeLuminexGroupsProvider(), new FakeLogger(),
                new FakeUpdateChecker(null));

            await vm.CheckForUpdateAsync();

            Assert.Null(vm.NewRelease);
            Assert.False(vm.IsUpdateAvailable);
        }

        private class FakeUpdateChecker : IUpdateChecker
        {
            private readonly ReleaseInfo? _release;
            public FakeUpdateChecker(ReleaseInfo? release) => _release = release;
            public Task<ReleaseInfo?> GetNewerReleaseAsync() => Task.FromResult(_release);
        }
    }
}
