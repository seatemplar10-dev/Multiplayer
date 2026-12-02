using System.Collections.Generic;
using FluentAssertions;
using Multiplayer.Common;

namespace Tests;

[TestFixture]
public class ConfigJoinPolicyTest
{
    private const string VefId = "oskarpotocki.vanillafactionsexpanded.core";
    private const string MsfFile = MsfPathPolicy.MsfSettingsFile;

    private static readonly string[] IgnoredMods =
    {
        "rwmt.multiplayer",
        "ilyvion.loadingprogress",
    };

    private const string MsfXmlA = "<SettingsBlock><ModSettings><smartFarming>True</smartFarming></ModSettings></SettingsBlock>";
    private const string MsfXmlB = "<SettingsBlock><ModSettings><smartFarming>False</smartFarming></ModSettings></SettingsBlock>";

    [Test]
    public void S1_HasConfigsTrue_MsfDiffers_MismatchesAndBlocksWithFixAndRestart()
    {
        var eval = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: true,
            remoteConfigs: new[] { new ConfigEntry(VefId, MsfFile, MsfXmlA) },
            localConfigs: new[] { new ConfigEntry(VefId, MsfFile, MsfXmlB) },
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: MsfXmlB,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: true);

        eval.ConfigsMatch.Should().BeFalse();
        eval.FileDiffs.Should().ContainSingle(d => d.FileName == MsfFile);
        eval.ConnectAnywayDisabledReason.Should().NotBeNull();
        eval.ConnectAnywayDisabledReason.Should().Contain("Fix and restart");
        eval.ConnectAnywayDisabledReason.Should().Contain("Apply configs");
    }

    [Test]
    public void S2_HasConfigsFalse_MsfDiffers_MismatchesAndBlocksWithSyncConfigsOff()
    {
        var eval = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: false,
            remoteConfigs: new[] { new ConfigEntry(VefId, MsfFile, MsfXmlA) },
            localConfigs: new ConfigEntry[0],
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: MsfXmlB,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: true);

        eval.ConfigsMatch.Should().BeFalse();
        eval.FileDiffs.Should().ContainSingle(d => d.FileName == MsfFile && d.Status == ConfigDiffKind.Modified);
        eval.ConnectAnywayDisabledReason.Should().NotBeNull();
        eval.ConnectAnywayDisabledReason.Should().Contain("'Sync configs' off");
    }

    [Test]
    public void S3_HasConfigsTrue_MsfMatchesCanonically_MatchesAndDoesNotBlock()
    {
        const string hostMsf = "<!-- comment -->\r\n<SettingsBlock>\r\n  <ModSettings>\r\n    <b>2</b>\r\n    <a>1</a>\r\n  </ModSettings>\r\n</SettingsBlock>";
        const string localMsf = "<SettingsBlock><ModSettings><a>1</a><b>2</b></ModSettings></SettingsBlock>";

        var eval = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: true,
            remoteConfigs: new[] { new ConfigEntry(VefId, MsfFile, hostMsf) },
            localConfigs: new[] { new ConfigEntry(VefId, MsfFile, localMsf) },
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: localMsf,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: true);

        eval.ConfigsMatch.Should().BeTrue();
        eval.FileDiffs.Should().BeEmpty();
        eval.ConnectAnywayDisabledReason.Should().BeNull();
    }

    [Test]
    public void S4_M5_HasConfigsTrue_RegularNonMsfConfigDiffers_MismatchesButDoesNotBlockConnectAnyway()
    {
        const string ceHost = "<SettingsBlock><ModSettings><enableAmmoSystem>True</enableAmmoSystem></ModSettings></SettingsBlock>";
        const string ceLocal = "<SettingsBlock><ModSettings><enableAmmoSystem>False</enableAmmoSystem></ModSettings></SettingsBlock>";

        var eval = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: true,
            remoteConfigs: new[]
            {
                new ConfigEntry(VefId, MsfFile, MsfXmlA),
                new ConfigEntry("ceteam.combatextended", "Controller", ceHost),
            },
            localConfigs: new[]
            {
                new ConfigEntry(VefId, MsfFile, MsfXmlA),
                new ConfigEntry("ceteam.combatextended", "Controller", ceLocal),
            },
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: MsfXmlA,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: true);

        eval.ConfigsMatch.Should().BeFalse();
        eval.FileDiffs.Should().ContainSingle(d => d.ModId == "ceteam.combatextended" && d.FileName == "Controller");
        // M5: Fold 5b stays DEFERRED — regular non-MSF config diff MUST NOT block "Connect anyway"
        eval.ConnectAnywayDisabledReason.Should().BeNull();
    }

    [Test]
    public void S5_HasConfigsTrue_OnlyIgnoredUiKeysOrIgnoredModsDiffer_MatchesAndDoesNotBlock()
    {
        const string uiHost = "<SettingsBlock><ModSettings><windowSizes>100</windowSizes><logUnpatchedDefs>True</logUnpatchedDefs><realKey>1</realKey></ModSettings></SettingsBlock>";
        const string uiLocal = "<SettingsBlock><ModSettings><windowSizes>999</windowSizes><logUnpatchedDefs>False</logUnpatchedDefs><realKey>1</realKey></ModSettings></SettingsBlock>";

        var eval = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: true,
            remoteConfigs: new[]
            {
                new ConfigEntry("some.mod", "SomeMod", uiHost),
                new ConfigEntry("ilyvion.loadingprogress", "LoadingProgressMod", "<SettingsBlock><x>1</x></SettingsBlock>"),
                new ConfigEntry("rwmt.multiplayer", "MultiplayerMod", "<SettingsBlock><x>1</x></SettingsBlock>"),
            },
            localConfigs: new[]
            {
                new ConfigEntry("some.mod", "SomeMod", uiLocal),
                new ConfigEntry("ilyvion.loadingprogress", "LoadingProgressMod", "<SettingsBlock><x>2</x></SettingsBlock>"),
                new ConfigEntry("rwmt.multiplayer", "MultiplayerMod", "<SettingsBlock><x>2</x></SettingsBlock>"),
            },
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: false,
            localMsfContents: null,
            localMsfPath: null,
            blockOnMsfDiff: true);

        eval.ConfigsMatch.Should().BeTrue();
        eval.FileDiffs.Should().BeEmpty();
        eval.ConnectAnywayDisabledReason.Should().BeNull();
    }

    [Test]
    public void S6_HasConfigsFalse_EmptySentinelVsPresentBlocks_BothAbsentMatches()
    {
        // Host sent "" (absent file / all defaults), local has MSF file -> mismatch + blocked
        var mismatch = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: false,
            remoteConfigs: new[] { new ConfigEntry(VefId, MsfFile, "") },
            localConfigs: new ConfigEntry[0],
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: MsfXmlA,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: true);

        mismatch.ConfigsMatch.Should().BeFalse();
        mismatch.FileDiffs.Should().ContainSingle(d => d.Status == ConfigDiffKind.LocalOnly);
        mismatch.ConnectAnywayDisabledReason.Should().NotBeNull();

        // Both absent (host sent "", local is null) -> match + open
        var match = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: false,
            remoteConfigs: new[] { new ConfigEntry(VefId, MsfFile, "") },
            localConfigs: new ConfigEntry[0],
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: null,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: true);

        match.ConfigsMatch.Should().BeTrue();
        match.FileDiffs.Should().BeEmpty();
        match.ConnectAnywayDisabledReason.Should().BeNull();
    }

    [Test]
    public void S7_HasConfigsFalse_HostSentNoMsfRecord_MatchesWithoutFalseBlock()
    {
        var eval = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: false,
            remoteConfigs: new ConfigEntry[0],
            localConfigs: new ConfigEntry[0],
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: MsfXmlA,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: true);

        eval.ConfigsMatch.Should().BeTrue();
        eval.FileDiffs.Should().BeEmpty();
        eval.ConnectAnywayDisabledReason.Should().BeNull();
        eval.HostSentNoMsfRecordWhenConfigsOff.Should().BeTrue();
    }

    [Test]
    public void S8_LabOff486_DisablesBlockingAndSkipsMsfWhenHasConfigsFalse()
    {
        var withConfigs = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: true,
            remoteConfigs: new[] { new ConfigEntry(VefId, MsfFile, MsfXmlA) },
            localConfigs: new[] { new ConfigEntry(VefId, MsfFile, MsfXmlB) },
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: MsfXmlB,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: false);

        withConfigs.ConfigsMatch.Should().BeFalse();
        withConfigs.ConnectAnywayDisabledReason.Should().BeNull();

        var withoutConfigs = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: false,
            remoteConfigs: new[] { new ConfigEntry(VefId, MsfFile, MsfXmlA) },
            localConfigs: new ConfigEntry[0],
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: MsfXmlB,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: false);

        withoutConfigs.ConfigsMatch.Should().BeTrue();
        withoutConfigs.FileDiffs.Should().BeEmpty();
        withoutConfigs.ConnectAnywayDisabledReason.Should().BeNull();
    }

    [Test]
    public void S9a_UnignoredNonMsfKeyDiff_SuchAsLastVersion_DoesNotBlockConnectAnyway()
    {
        // Generic "LastVersion" stays OUT of global IgnoredLeafElementNames, so configsMatch=false,
        // yet M5 guarantees it does NOT block "Connect anyway".
        const string hostXml = "<SettingsBlock><ModSettings><LastVersion>1.7.0</LastVersion></ModSettings></SettingsBlock>";
        const string localXml = "<SettingsBlock><ModSettings><LastVersion>1.6.9</LastVersion></ModSettings></SettingsBlock>";

        var eval = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: true,
            remoteConfigs: new[] { new ConfigEntry("dubwise.rimatomics", "RimatomicsMod", hostXml) },
            localConfigs: new[] { new ConfigEntry("dubwise.rimatomics", "RimatomicsMod", localXml) },
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: MsfXmlA,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: true);

        eval.ConfigsMatch.Should().BeFalse();
        eval.FileDiffs.Should().ContainSingle(d => d.ModId == "dubwise.rimatomics");
        eval.ConnectAnywayDisabledReason.Should().BeNull();
    }

    [Test]
    public void S9b_IgnoredPerPcTimestampAndNoticeKeys_MatchAndDoNotBlock()
    {
        const string hostXml = "<SettingsBlock><ModSettings><AboutFileLastWriteTimeUtcTicks>639314101283117828</AboutFileLastWriteTimeUtcTicks><lastSeenVersion>2.0</lastSeenVersion><lastSeenUpdateNoticeVersion>1.2</lastSeenUpdateNoticeVersion><showHands>True</showHands></ModSettings></SettingsBlock>";
        const string localXml = "<SettingsBlock><ModSettings><AboutFileLastWriteTimeUtcTicks>639308516534988413</AboutFileLastWriteTimeUtcTicks><lastSeenVersion>1.9</lastSeenVersion><lastSeenUpdateNoticeVersion>1.1</lastSeenUpdateNoticeVersion><showHands>True</showHands></ModSettings></SettingsBlock>";

        var eval = ConfigJoinPolicy.Evaluate(
            remoteHasConfigs: true,
            remoteConfigs: new[] { new ConfigEntry("mlie.showmeyourhands", "ShowMeYourHandsMod", hostXml) },
            localConfigs: new[] { new ConfigEntry("mlie.showmeyourhands", "ShowMeYourHandsMod", localXml) },
            ignoredModIds: IgnoredMods,
            msfLoadedLocally: true,
            localMsfContents: MsfXmlA,
            localMsfPath: "Config/ModSettingsFrameworkMod_Settings.xml",
            blockOnMsfDiff: true);

        eval.ConfigsMatch.Should().BeTrue();
        eval.FileDiffs.Should().BeEmpty();
        eval.ConnectAnywayDisabledReason.Should().BeNull();
    }
}
