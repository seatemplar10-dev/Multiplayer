using FluentAssertions;
using Multiplayer.Client.Util;
using Multiplayer.Common;

namespace Tests;

// FIXES row 512: SettingsStoreHash (store list, hashes, ignored mods, diff).
[TestFixture]
public class SettingsStoreHashTest
{
    private static string MakeRoot(params (string rel, string text)[] files)
    {
        var root = Path.Combine(Path.GetTempPath(), "row512_" + Guid.NewGuid().ToString("N"));
        foreach (var (rel, text) in files)
        {
            var p = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
        }
        return root;
    }

    private static readonly (string, string)[] Base =
    [
        ("Config/Mod_111_RjwMod.xml", "a"), ("Config/Mod_222_Other.xml", "b"), ("Config/Mod_999_Ignored.xml", "c"),
        ("Config/ModSettingsFrameworkMod_Settings.xml", "m"), ("Config/KeyPrefs.xml", "k"), ("Config/ModsConfig.xml", "x"),
        ("HugsLib/ModSettings.xml", "h"),
    ];

    [Test]
    public void ListsStoresAndSkipsIgnoredAndNonStores()
    {
        var root = MakeRoot(Base);
        var files = SettingsStoreHash.ListStoreFiles(root, ["999"]);
        files.Should().Equal("Config/ModSettingsFrameworkMod_Settings.xml", "Config/Mod_111_RjwMod.xml",
            "Config/Mod_222_Other.xml", "HugsLib/ModSettings.xml");
    }

    [Test]
    public void LinesCarrySha256AndAreSorted()
    {
        var root = MakeRoot(("Config/Mod_1_A.xml", "abc"));
        var lines = SettingsStoreHash.ComputeLines(root, null);
        lines.Should().Equal("Config/Mod_1_A.xml\tba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    }

    [Test]
    public void EqualFoldersAreNotFlagged()
    {
        var a = SettingsStoreHash.ComputeLines(MakeRoot(Base), null);
        var b = SettingsStoreHash.ComputeLines(MakeRoot(Base), null);
        SettingsStoreHash.Diff(a, b).Should().BeEmpty();
    }

    [Test]
    public void DifferentModFileIsFlagged()
    {
        var other = Base.Select(f => f.Item1 == "Config/Mod_111_RjwMod.xml" ? (f.Item1, "changed") : f).ToArray();
        SettingsStoreHash.Diff(SettingsStoreHash.ComputeLines(MakeRoot(Base), null), SettingsStoreHash.ComputeLines(MakeRoot(other), null))
            .Should().Equal("Config/Mod_111_RjwMod.xml");
    }

    [Test]
    public void DifferentMsfFileIsFlagged()
    {
        var other = Base.Select(f => f.Item1.Contains("ModSettingsFramework") ? (f.Item1, "changed") : f).ToArray();
        SettingsStoreHash.Diff(SettingsStoreHash.ComputeLines(MakeRoot(Base), null), SettingsStoreHash.ComputeLines(MakeRoot(other), null))
            .Should().Equal("Config/ModSettingsFrameworkMod_Settings.xml");
    }

    [Test]
    public void MissingFileIsFlaggedBothWays()
    {
        var fewer = Base.Where(f => f.Item1 != "Config/Mod_222_Other.xml").ToArray();
        var a = SettingsStoreHash.ComputeLines(MakeRoot(Base), null);
        var b = SettingsStoreHash.ComputeLines(MakeRoot(fewer), null);
        SettingsStoreHash.Diff(a, b).Should().Equal("Config/Mod_222_Other.xml");
        SettingsStoreHash.Diff(b, a).Should().Equal("Config/Mod_222_Other.xml");
    }

    [Test]
    public void IgnoredModDifferenceIsNotFlagged()
    {
        var other = Base.Select(f => f.Item1.Contains("Mod_999") ? (f.Item1, "changed") : f).ToArray();
        SettingsStoreHash.Diff(SettingsStoreHash.ComputeLines(MakeRoot(Base), ["999"]), SettingsStoreHash.ComputeLines(MakeRoot(other), ["999"]))
            .Should().BeEmpty();
    }

    [Test]
    public void PackRoundTripsAndKinds()
    {
        var lines = SettingsStoreHash.ComputeLines(MakeRoot(Base), null);
        SettingsStoreHash.Unpack(SettingsStoreHash.Pack(lines)).Should().Equal(lines);
        SettingsStoreHash.Unpack("").Should().BeEmpty();
        SettingsStoreHash.Kind("Config/ModSettingsFrameworkMod_Settings.xml").Should().Be("MSF");
        SettingsStoreHash.Kind("Config/Mod_1_A.xml").Should().Be("Mod_*.xml");
        SettingsStoreHash.Kind("HugsLib/ModSettings.xml").Should().Be("HugsLib");
    }

    [Test]
    public void ComputeDigest_Is32Bytes_OrderIndependent_AndSensitiveToChanges()
    {
        var lines = SettingsStoreHash.ComputeLines(MakeRoot(Base), []);
        var digest = SettingsStoreHash.ComputeDigest(lines);
        var reversedDigest = SettingsStoreHash.ComputeDigest(lines.Reverse().ToArray());

        digest.Should().HaveCount(32);
        SettingsStoreHash.DigestsEqual(digest, reversedDigest).Should().BeTrue();

        var modified = lines.ToArray();
        modified[0] += "x";
        SettingsStoreHash.DigestsEqual(digest, SettingsStoreHash.ComputeDigest(modified)).Should().BeFalse();
        SettingsStoreHash.DigestsEqual(digest, []).Should().BeFalse();
    }

    [Test]
    public void PackGzip_AndChunks_RoundTripOver41836BytePayload()
    {
        var lines = Enumerable.Range(0, 500)
            .Select(i =>
            {
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(i))).ToLowerInvariant();
                return $"Config/Mod_{100000 + i}_Settings_{i}.xml\t{hash}";
            })
            .ToArray();
        var rawLen = SettingsStoreHash.Pack(lines).Length;
        rawLen.Should().BeGreaterThan(41836);

        var gz = SettingsStoreHash.PackGzip(lines);
        gz.Length.Should().BeLessThan(rawLen);

        var chunks = SettingsStoreHash.SplitChunks(gz, chunkSize: 4096);
        chunks.Count.Should().BeGreaterThan(1);
        chunks.Should().OnlyContain(c => c.Length <= 4096);

        var restored = SettingsStoreHash.UnpackGzip(SettingsStoreHash.CombineChunks(chunks));
        restored.Should().Equal(lines);
    }

    [Test]
    public void ActiveFolderFilter_SkipsOrphanedModFilesAndKeepsActiveAndSharedStores()
    {
        var withOrphan = Base.Append(("Config/Mod_888_OrphanedMod.xml", "stale")).ToArray();
        var root = MakeRoot(withOrphan);

        var files = SettingsStoreHash.ListStoreFiles(root, ignoredFolders: ["999"], activeFolders: ["111", "999"]);

        files.Should().Equal(
            "Config/ModSettingsFrameworkMod_Settings.xml",
            "Config/Mod_111_RjwMod.xml",
            "HugsLib/ModSettings.xml");
    }

    [Test]
    public void CanonicalXmlHashing_IgnoresFormattingCommentsAndUiLeafKeys()
    {
        const string hostXml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<SettingsBlock>\r\n" +
            "  <!-- comment -->\r\n" +
            "  <ModSettings Class=\"Sim.Settings\">\r\n" +
            "    <windowSizes><w>100</w></windowSizes>\r\n" +
            "    <logUnpatchedDefs>True</logUnpatchedDefs>\r\n" +
            "    <simValue>42</simValue>\r\n" +
            "  </ModSettings>\r\n" +
            "</SettingsBlock>\r\n";

        const string localXml =
            "<SettingsBlock><ModSettings Class=\"Sim.Settings\"><simValue>42</simValue><logUnpatchedDefs>False</logUnpatchedDefs></ModSettings></SettingsBlock>";

        const string changedXml =
            "<SettingsBlock><ModSettings Class=\"Sim.Settings\"><simValue>99</simValue></ModSettings></SettingsBlock>";

        var a = SettingsStoreHash.ComputeLines(MakeRoot(("Config/Mod_111_Sim.xml", hostXml)), null, ["111"]);
        var b = SettingsStoreHash.ComputeLines(MakeRoot(("Config/Mod_111_Sim.xml", localXml)), null, ["111"]);
        var c = SettingsStoreHash.ComputeLines(MakeRoot(("Config/Mod_111_Sim.xml", changedXml)), null, ["111"]);

        SettingsStoreHash.Diff(a, b).Should().BeEmpty();
        SettingsStoreHash.Diff(a, c).Should().Equal("Config/Mod_111_Sim.xml");
    }

    [Test]
    public void ResolveModId_ExtractsFromModFilename_HugsLib_Msf_AndFolderMap()
    {
        SettingsStoreHash.ResolveModId("Config/Mod_example.mod_ExampleMod.xml").Should().Be("example.mod");
        SettingsStoreHash.ResolveModId("Config/Mod_2890901044_Controller.xml").Should().Be("2890901044");
        SettingsStoreHash.ResolveModId("HugsLib/ModSettings.xml").Should().Be(SettingsStoreHash.HugsLibModId);
        SettingsStoreHash.ResolveModId(@"C:\SaveData\HugsLib\ModSettings.xml").Should().Be(SettingsStoreHash.HugsLibModId);
        SettingsStoreHash.ResolveModId("Config/ModSettingsFrameworkMod_Settings.xml").Should().Be("ModSettingsFrameworkMod_Settings");

        var folderMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["2890901044"] = "ceteam.combatextended",
            ["My"] = "author.short",
            ["My_Mod_Folder"] = "author.longmod",
        };
        SettingsStoreHash.ResolveModId("Config/Mod_2890901044_Controller.xml", folderMap).Should().Be("ceteam.combatextended");
        SettingsStoreHash.ResolveModId("Config/Mod_My_Mod_Folder_My_Settings.xml", folderMap).Should().Be("author.longmod");
    }

    [Test]
    public void HashFile_AndComputeLines_PassResolvedModId_ToConfigDiffEngineIgnoredXPaths()
    {
        const string modId = "test.w0.xpathmod";
        const string hostXml = """
            <SettingsBlock>
              <ModSettings Class="Test.Settings">
                <localOnlyCache>host-pc-path</localOnlyCache>
                <simRate>2</simRate>
              </ModSettings>
            </SettingsBlock>
            """;
        const string localXml = """
            <SettingsBlock>
              <ModSettings Class="Test.Settings">
                <localOnlyCache>client-pc-path</localOnlyCache>
                <simRate>2</simRate>
              </ModSettings>
            </SettingsBlock>
            """;
        const string simChangedXml = """
            <SettingsBlock>
              <ModSettings Class="Test.Settings">
                <localOnlyCache>host-pc-path</localOnlyCache>
                <simRate>5</simRate>
              </ModSettings>
            </SettingsBlock>
            """;

        ConfigDiffEngine.IgnoredXPathsByMod[modId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localOnlyCache"
        };
        try
        {
            var rel = $"Config/Mod_{modId}_Settings.xml";
            var rootHost = MakeRoot((rel, hostXml));
            var rootLocal = MakeRoot((rel, localXml));
            var rootChanged = MakeRoot((rel, simChangedXml));

            SettingsStoreHash.HashFile(Path.Combine(rootHost, rel))
                .Should().Be(SettingsStoreHash.HashFile(Path.Combine(rootLocal, rel)));

            var hostLines = SettingsStoreHash.ComputeLines(rootHost, [], [modId]);
            var localLines = SettingsStoreHash.ComputeLines(rootLocal, [], [modId]);
            var changedLines = SettingsStoreHash.ComputeLines(rootChanged, [], [modId]);

            SettingsStoreHash.Diff(hostLines, localLines).Should().BeEmpty();
            SettingsStoreHash.Diff(hostLines, changedLines).Should().Equal(rel);
        }
        finally
        {
            ConfigDiffEngine.IgnoredXPathsByMod.Remove(modId);
        }
    }

    [Test]
    public void ComputeLines_WithFolderToModIdMap_AppliesPerModIgnoredXPathsForWorkshopFolders()
    {
        const string workshopFolder = "2890901044";
        const string packageId = "test.w0.workshopmod";
        const string hostXml = "<SettingsBlock><ModSettings><uiCache>A</uiCache><damageMult>1.0</damageMult></ModSettings></SettingsBlock>";
        const string localXml = "<SettingsBlock><ModSettings><uiCache>B</uiCache><damageMult>1.0</damageMult></ModSettings></SettingsBlock>";
        const string changedXml = "<SettingsBlock><ModSettings><uiCache>A</uiCache><damageMult>2.0</damageMult></ModSettings></SettingsBlock>";

        var folderToModId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [workshopFolder] = packageId
        };

        ConfigDiffEngine.IgnoredXPathsByMod[packageId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "uiCache"
        };
        try
        {
            var rel = $"Config/Mod_{workshopFolder}_Controller.xml";
            var hostLines = SettingsStoreHash.ComputeLines(MakeRoot((rel, hostXml)), [], [workshopFolder], folderToModId);
            var localLines = SettingsStoreHash.ComputeLines(MakeRoot((rel, localXml)), [], [workshopFolder], folderToModId);
            var changedLines = SettingsStoreHash.ComputeLines(MakeRoot((rel, changedXml)), [], [workshopFolder], folderToModId);

            SettingsStoreHash.Diff(hostLines, localLines).Should().BeEmpty();
            SettingsStoreHash.Diff(hostLines, changedLines).Should().Equal(rel);
        }
        finally
        {
            ConfigDiffEngine.IgnoredXPathsByMod.Remove(packageId);
        }
    }

    [Test]
    public void HashFile_HugsLibSettings_AppliesIgnoredXPathsForHugsLibModId()
    {
        const string hostXml = "<ModsSettings><ModA><localHint>one</localHint><simFlag>True</simFlag></ModA></ModsSettings>";
        const string localXml = "<ModsSettings><ModA><localHint>two</localHint><simFlag>True</simFlag></ModA></ModsSettings>";

        bool hadExisting = ConfigDiffEngine.IgnoredXPathsByMod.TryGetValue(SettingsStoreHash.HugsLibModId, out var prev);
        var set = hadExisting && prev != null
            ? new HashSet<string>(prev, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        set.Add("ModA/localHint");
        ConfigDiffEngine.IgnoredXPathsByMod[SettingsStoreHash.HugsLibModId] = set;

        try
        {
            var a = SettingsStoreHash.ComputeLines(MakeRoot(("HugsLib/ModSettings.xml", hostXml)), [], []);
            var b = SettingsStoreHash.ComputeLines(MakeRoot(("HugsLib/ModSettings.xml", localXml)), [], []);
            SettingsStoreHash.Diff(a, b).Should().BeEmpty();
        }
        finally
        {
            if (hadExisting && prev != null)
                ConfigDiffEngine.IgnoredXPathsByMod[SettingsStoreHash.HugsLibModId] = prev;
            else
                ConfigDiffEngine.IgnoredXPathsByMod.Remove(SettingsStoreHash.HugsLibModId);
        }
    }
}
