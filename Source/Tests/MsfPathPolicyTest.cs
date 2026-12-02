using FluentAssertions;
using Multiplayer.Common;

namespace Tests;

[TestFixture]
public class MsfPathPolicyTest
{
    private const string TempPath = @"S:\SaveData\MultiplayerTempConfigs\Mod_oskarpotocki.vanillafactionsexpanded.core_ModSettingsFrameworkMod_Settings.xml";
    private const string LocalPath = @"S:\SaveData\Config\ModSettingsFrameworkMod_Settings.xml";
    private const string VefId = "oskarpotocki.vanillafactionsexpanded.core";
    private const string RegrowthId = "regrowth.botr.core";

    [Test]
    public void ArmA_ApplicableEarlyHook_ReadsAndComparesTempPath()
    {
        string read = MsfPathPolicy.ResolveReadPath(
            applicable: true,
            labOff294: false,
            tempPath: TempPath,
            localPath: LocalPath);

        read.Should().Be(TempPath);

        string compare = MsfPathPolicy.ResolveComparePath(
            applicable: true,
            readSeen: true,
            readPath: read,
            msfSettingsLoaded: true,
            labOff294: false,
            labOff449: false,
            tempPath: TempPath,
            localPath: LocalPath);

        compare.Should().Be(TempPath);
    }

    [Test]
    public void ArmB_LateHookDefense_HonestCompareReturnsLocalPath()
    {
        // Applicable=true, but ReadModSettings ran before our hook (readSeen=false, msfSettingsLoaded=true):
        // compare MUST return localPath, never false-matching an unread temp file.
        string compare = MsfPathPolicy.ResolveComparePath(
            applicable: true,
            readSeen: false,
            readPath: null,
            msfSettingsLoaded: true,
            labOff294: false,
            labOff449: false,
            tempPath: TempPath,
            localPath: LocalPath);

        compare.Should().Be(LocalPath);
    }

    [Test]
    public void ArmSP_NotApplicable_BothReadAndCompareReturnLocalPath()
    {
        MsfPathPolicy.ResolveReadPath(
            applicable: false,
            labOff294: false,
            tempPath: TempPath,
            localPath: LocalPath).Should().Be(LocalPath);

        MsfPathPolicy.ResolveComparePath(
            applicable: false,
            readSeen: true,
            readPath: LocalPath,
            msfSettingsLoaded: true,
            labOff294: false,
            labOff449: false,
            tempPath: TempPath,
            localPath: LocalPath).Should().Be(LocalPath);
    }

    [Test]
    public void ArmLabOff_294And449_RestoreOldPaths()
    {
        // LabOff 294: MSF redirect off -> read & compare both return localPath
        MsfPathPolicy.ResolveReadPath(
            applicable: true,
            labOff294: true,
            tempPath: TempPath,
            localPath: LocalPath).Should().Be(LocalPath);

        MsfPathPolicy.ResolveComparePath(
            applicable: true,
            readSeen: true,
            readPath: TempPath,
            msfSettingsLoaded: true,
            labOff294: true,
            labOff449: false,
            tempPath: TempPath,
            localPath: LocalPath).Should().Be(LocalPath);

        // LabOff 449: honest-path defense off -> late hook falls back to applicable ? tempPath : localPath
        MsfPathPolicy.ResolveComparePath(
            applicable: true,
            readSeen: false,
            readPath: null,
            msfSettingsLoaded: true,
            labOff294: false,
            labOff449: true,
            tempPath: TempPath,
            localPath: LocalPath).Should().Be(TempPath);
    }

    [Test]
    public void S10_M4_VefAndRegrowthInEitherOrder_YieldSameDeterministicOwnerId()
    {
        var ignored = new[] { "rwmt.multiplayer" };

        string orderVefFirst = MsfPathPolicy.ResolveOwnerModId(
            activeModIds: new[] { "ludeon.rimworld", VefId, RegrowthId },
            assemblyOwnerModId: VefId,
            ignoredModIds: ignored);

        string orderRegrowthFirst = MsfPathPolicy.ResolveOwnerModId(
            activeModIds: new[] { "ludeon.rimworld", RegrowthId, VefId },
            assemblyOwnerModId: RegrowthId,
            ignoredModIds: ignored);

        orderVefFirst.Should().Be(VefId);
        orderRegrowthFirst.Should().Be(VefId);
        orderVefFirst.Should().Be(orderRegrowthFirst);

        // ReGrowth alone resolves to ReGrowth
        MsfPathPolicy.ResolveOwnerModId(
            activeModIds: new[] { "ludeon.rimworld", RegrowthId },
            assemblyOwnerModId: RegrowthId,
            ignoredModIds: ignored).Should().Be(RegrowthId);

        // Third-party MSF carrier falls back to assembly owner
        MsfPathPolicy.ResolveOwnerModId(
            activeModIds: new[] { "ludeon.rimworld", "third.party.msf" },
            assemblyOwnerModId: "third.party.msf",
            ignoredModIds: ignored).Should().Be("third.party.msf");

        // Ignored assembly owner (e.g., rwmt.multiplayer) falls back to ludeon.rimworld
        MsfPathPolicy.ResolveOwnerModId(
            activeModIds: new[] { "ludeon.rimworld", "rwmt.multiplayer" },
            assemblyOwnerModId: "rwmt.multiplayer",
            ignoredModIds: ignored).Should().Be(MsfPathPolicy.FallbackOwnerModId);
    }
}
