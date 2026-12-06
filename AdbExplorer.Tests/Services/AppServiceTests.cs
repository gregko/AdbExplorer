using AdbExplorer.Services;
using Xunit;

namespace AdbExplorer.Tests.Services
{
    public class AppServiceTests
    {
        [Fact]
        public void GetWsaAppSettingsUri_ReturnsPackageSpecificDeepLink()
        {
            string uri = AppService.GetWsaAppSettingsUri("com.android.chrome");

            Assert.Equal("wsa-client://app-settings?package=com.android.chrome", uri);
        }

        [Fact]
        public void IsSuccessfulAdbUninstall_ReturnsTrueOnlyForSuccessLine()
        {
            Assert.True(AppService.IsSuccessfulAdbUninstall("Success\r\n", ""));
            Assert.False(AppService.IsSuccessfulAdbUninstall("Failure [DELETE_FAILED_INTERNAL_ERROR]\r\n", ""));
            Assert.False(AppService.IsSuccessfulAdbUninstall("", "error: device unauthorized\r\n"));
        }

        [Fact]
        public void ParseLauncherPackages_ReadsComponentsListing()
        {
            string output =
                "com.android.chrome/com.google.android.apps.chrome.Main\n" +
                "com.android.contacts/.activities.PeopleActivity\n" +
                "com.hyperionics.avar/.SpeakReferenceActivity\n" +
                "com.hyperionics.avar/.OtherLauncherActivity\n";

            var packages = AppService.ParseLauncherPackages(output);

            Assert.Equal(new[] { "com.android.chrome", "com.android.contacts", "com.hyperionics.avar" },
                packages.OrderBy(p => p, StringComparer.Ordinal));
        }

        [Fact]
        public void ParseLauncherPackages_ReadsBriefListingAndSkipsOtherLines()
        {
            string output =
                "28 activities found:\r\n" +
                "  Activity #0:\r\n" +
                "    priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true\r\n" +
                "    com.google.android.gm/.ConversationListActivityGmail\r\n" +
                "Error: Unknown option: --components\r\n";

            var packages = AppService.ParseLauncherPackages(output);

            Assert.Equal(new[] { "com.google.android.gm" }, packages);
        }

        [Fact]
        public void ParseUserInstalledPackages_KeepsOnlyPackagesUnderData()
        {
            string output =
                "package:/data/app/~~JUnToARp7yTst--hYe8swg==/com.hyperionics.avar-YsUb==/base.apk=com.hyperionics.avar\n" +
                "package:/data/app/~~a6Fk==/com.google.android.gm-hB5e==/base.apk=com.google.android.gm\n" +
                "package:/system_ext/priv-app/Settings/Settings.apk=com.android.settings\n" +
                "package:/product/app/MineSweeper/MineSweeper.apk=pl.kvc.minesweeper\n";

            var packages = AppService.ParseUserInstalledPackages(output);

            Assert.Equal(new[] { "com.google.android.gm", "com.hyperionics.avar" },
                packages.OrderBy(p => p, StringComparer.Ordinal));
        }

        [Fact]
        public void ParseWsaShortcutPackage_ReadsWsaLaunchArgumentsOnly()
        {
            Assert.Equal("com.hyperionics.avar", AppService.ParseWsaShortcutPackage("/launch wsa://com.hyperionics.avar"));
            Assert.Null(AppService.ParseWsaShortcutPackage("-launch com.hyperionics.avar"));
            Assert.Null(AppService.ParseWsaShortcutPackage("/modify com.google.android.youtube"));
            Assert.Null(AppService.ParseWsaShortcutPackage(""));
        }
    }
}
