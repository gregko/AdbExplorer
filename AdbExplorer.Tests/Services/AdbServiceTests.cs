using AdbExplorer.Services;
using Xunit;

namespace AdbExplorer.Tests.Services
{
    public class AdbServiceTests
    {
        [Fact]
        public void ParseRootProbe_ReadsUidAndDebuggable()
        {
            Assert.Equal(("2000", true), AdbService.ParseRootProbe("2000\n1\n"));
            Assert.Equal(("0", true), AdbService.ParseRootProbe("0\r\n1\r\n"));
            Assert.Equal(("2000", false), AdbService.ParseRootProbe("2000\n0\n"));
            Assert.Equal(("2000", false), AdbService.ParseRootProbe("2000\n\n"));
        }

        [Fact]
        public void ParseRootProbe_IgnoresErrorOutput()
        {
            Assert.Equal(("", false), AdbService.ParseRootProbe("error: device offline\n"));
            Assert.Equal(("", false), AdbService.ParseRootProbe(""));
        }

        [Fact]
        public void IsAdbdRestartAccepted_AcceptsRestartsAndNoOps()
        {
            Assert.True(AdbService.IsAdbdRestartAccepted("restarting adbd as root", asRoot: true));
            Assert.True(AdbService.IsAdbdRestartAccepted("adbd is already running as root", asRoot: true));
            Assert.True(AdbService.IsAdbdRestartAccepted("restarting adbd as non root", asRoot: false));
            Assert.True(AdbService.IsAdbdRestartAccepted("adbd not running as root", asRoot: false));
        }

        [Fact]
        public void IsAdbdRestartAccepted_RejectsRefusals()
        {
            Assert.False(AdbService.IsAdbdRestartAccepted("adbd cannot run as root in production builds", asRoot: true));
            Assert.False(AdbService.IsAdbdRestartAccepted(
                "ADB Root access is disabled by system setting - enable in Settings -> System -> Developer options",
                asRoot: true));
            Assert.False(AdbService.IsAdbdRestartAccepted("", asRoot: true));
        }
    }
}
