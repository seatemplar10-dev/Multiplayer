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

    // FIXES row 594: forward config overlay unit tests.
    [Test]
    public void Overlay_ReplacesLocalFile_AndMatchesHostWithIdenticalContent()
    {
        const string workshopFolder = "2890901044";
        const string packageId = "test.row594.mod";
        const string rel = "Config/Mod_2890901044_Controller.xml";
        const string hostXml = "<SettingsBlock><ModSettings><damageMult>2.5</damageMult></ModSettings></SettingsBlock>";
        const string staleLocalXml = "<SettingsBlock><ModSettings><damageMult>1.0</damageMult></ModSettings></SettingsBlock>";
        const string tempHostXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<!-- temp copy -->\r\n<SettingsBlock>\r\n  <ModSettings>\r\n    <damageMult>2.5</damageMult>\r\n  </ModSettings>\r\n</SettingsBlock>";

        var folderToModId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [workshopFolder] = packageId
        };

        var hostRoot = MakeRoot((rel, hostXml));
        var localRoot = MakeRoot((rel, staleLocalXml));
        var tempDir = MakeRoot(("Mod_test.row594.mod_Controller.xml", tempHostXml));
        var tempPath = Path.Combine(tempDir, "Mod_test.row594.mod_Controller.xml");

        var overlay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [rel] = tempPath
        };

        var hostLines = SettingsStoreHash.ComputeLines(hostRoot, [], [workshopFolder], folderToModId);
        var joinerLines = SettingsStoreHash.ComputeLines(localRoot, [], [workshopFolder], folderToModId, overlay);

        SettingsStoreHash.Diff(hostLines, joinerLines).Should().BeEmpty();
        joinerLines.Should().Equal(hostLines);
    }

    [Test]
    public void Overlay_MissingOrEmptyPath_DropsLineWithoutLocalFallback()
    {
        var localRoot = MakeRoot(
            ("Config/Mod_111_A.xml", "stale-a"),
            ("Config/Mod_222_B.xml", "stale-b"),
            ("Config/Mod_333_C.xml", "keep-c"),
            ("Config/Mod_444_D.xml", "stale-d"));

        var overlay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Config/Mod_111_A.xml"] = Path.Combine(localRoot, "nonexistent_temp.xml"),
            ["Config/Mod_222_B.xml"] = "",
            ["Config/Mod_444_D.xml"] = null!
        };

        var lines = SettingsStoreHash.ComputeLines(localRoot, [], ["111", "222", "333", "444"], null!, overlay);

        lines.Should().Equal("Config/Mod_333_C.xml\t" + SettingsStoreHash.HashFile(Path.Combine(localRoot, "Config/Mod_333_C.xml"), "333"));
    }

    [Test]
    public void Overlay_ScannedKeyOutsideOverlay_KeepsLocalFile()
    {
        var localRoot = MakeRoot(
            ("Config/Mod_111_A.xml", "local-a"),
            ("Config/Mod_222_B.xml", "local-b"),
            ("HugsLib/ModSettings.xml", "local-hugs"));
        var tempDir = MakeRoot(("Mod_author.a_A.xml", "overlay-a"));
        var tempPath = Path.Combine(tempDir, "Mod_author.a_A.xml");

        var overlay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Config/Mod_111_A.xml"] = tempPath
        };

        var lines = SettingsStoreHash.ComputeLines(localRoot, [], ["111", "222"], null!, overlay);

        lines.Should().Equal(
            "Config/Mod_111_A.xml\t" + SettingsStoreHash.HashFile(tempPath, "111"),
            "Config/Mod_222_B.xml\t" + SettingsStoreHash.HashFile(Path.Combine(localRoot, "Config/Mod_222_B.xml"), "222"),
            "HugsLib/ModSettings.xml\t" + SettingsStoreHash.HashFile(Path.Combine(localRoot, "HugsLib/ModSettings.xml"), SettingsStoreHash.HugsLibModId));
    }

    [Test]
    public void Overlay_OnlyKeyAbsentFromLocal_IsAddedAndSortedOrdinal()
    {
        var localRoot = MakeRoot(
            ("Config/Mod_200_Mid.xml", "mid"),
            ("HugsLib/ModSettings.xml", "hugs"));
        var tempDir = MakeRoot(
            ("temp_first.xml", "first"),
            ("temp_last.xml", "last"));

        var tempFirst = Path.Combine(tempDir, "temp_first.xml");
        var tempLast = Path.Combine(tempDir, "temp_last.xml");
        var overlay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Config/Mod_300_Last.xml"] = tempLast,
            ["Config/Mod_100_First.xml"] = tempFirst,
            ["Config/Mod_050_Missing.xml"] = Path.Combine(tempDir, "does_not_exist.xml")
        };

        var lines = SettingsStoreHash.ComputeLines(localRoot, [], ["200"], null!, overlay);

        lines.Select(l => l.Split('\t')[0]).Should().Equal(
            "Config/Mod_100_First.xml",
            "Config/Mod_200_Mid.xml",
            "Config/Mod_300_Last.xml",
            "HugsLib/ModSettings.xml");
        lines[0].Should().Be("Config/Mod_100_First.xml\t" + SettingsStoreHash.HashFile(tempFirst, "100"));
        lines[2].Should().Be("Config/Mod_300_Last.xml\t" + SettingsStoreHash.HashFile(tempLast, "300"));
    }

    [Test]
    public void Overlay_PrefixSimilarKeys_DoNotCrossMatchAndResolveDistinctModIds()
    {
        const string modIdBar = "test.row594.foobar";
        const string modIdAddon = "test.row594.foobar_addon";
        const string relBar = "Config/Mod_foo.bar_Settings.xml";
        const string relAddon = "Config/Mod_foo.bar_addon_Settings.xml";

        var folderToModId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["foo.bar"] = modIdBar,
            ["foo.bar_addon"] = modIdAddon
        };

        ConfigDiffEngine.IgnoredXPathsByMod[modIdBar] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "barOnlyUi" };
        ConfigDiffEngine.IgnoredXPathsByMod[modIdAddon] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "addonOnlyUi" };

        try
        {
            var localRoot = MakeRoot(
                (relBar, "<SettingsBlock><ModSettings><barOnlyUi>local</barOnlyUi><v>1</v></ModSettings></SettingsBlock>"),
                (relAddon, "<SettingsBlock><ModSettings><addonOnlyUi>local</addonOnlyUi><barOnlyUi>same</barOnlyUi><v>2</v></ModSettings></SettingsBlock>"));

            var hostRoot = MakeRoot(
                (relBar, "<SettingsBlock><ModSettings><barOnlyUi>host</barOnlyUi><v>10</v></ModSettings></SettingsBlock>"),
                (relAddon, "<SettingsBlock><ModSettings><addonOnlyUi>host</addonOnlyUi><barOnlyUi>same</barOnlyUi><v>20</v></ModSettings></SettingsBlock>"));

            var tempDir = MakeRoot(
                ("temp_1.xml", "<SettingsBlock><ModSettings><barOnlyUi>temp</barOnlyUi><v>10</v></ModSettings></SettingsBlock>"),
                ("temp_2.xml", "<SettingsBlock><ModSettings><addonOnlyUi>temp</addonOnlyUi><barOnlyUi>same</barOnlyUi><v>20</v></ModSettings></SettingsBlock>"),
                ("temp_2_bad.xml", "<SettingsBlock><ModSettings><addonOnlyUi>temp</addonOnlyUi><barOnlyUi>different</barOnlyUi><v>20</v></ModSettings></SettingsBlock>"));

            var tempBar = Path.Combine(tempDir, "temp_1.xml");
            var tempAddon = Path.Combine(tempDir, "temp_2.xml");
            var tempAddonBad = Path.Combine(tempDir, "temp_2_bad.xml");

            // Overlaying only foo.bar must not cross-match foo.bar_addon
            var barOnlyLines = SettingsStoreHash.ComputeLines(
                localRoot, [], ["foo.bar", "foo.bar_addon"], folderToModId,
                new Dictionary<string, string> { [relBar] = tempBar });
            barOnlyLines.Should().Equal(
                relBar + "\t" + SettingsStoreHash.HashFile(tempBar, modIdBar),
                relAddon + "\t" + SettingsStoreHash.HashFile(Path.Combine(localRoot, relAddon), modIdAddon));

            // Overlaying both resolves each mod's distinct IgnoredXPaths from canonical rel (not temp filename)
            var hostLines = SettingsStoreHash.ComputeLines(hostRoot, [], ["foo.bar", "foo.bar_addon"], folderToModId);
            var bothLines = SettingsStoreHash.ComputeLines(
                localRoot, [], ["foo.bar", "foo.bar_addon"], folderToModId,
                new Dictionary<string, string> { [relBar] = tempBar, [relAddon] = tempAddon });
            SettingsStoreHash.Diff(hostLines, bothLines).Should().BeEmpty();

            // barOnlyUi is NOT ignored for foo.bar_addon, proving distinct modId resolution
            var addonMismatch = SettingsStoreHash.ComputeLines(
                localRoot, [], ["foo.bar", "foo.bar_addon"], folderToModId,
                new Dictionary<string, string> { [relBar] = tempBar, [relAddon] = tempAddonBad });
            SettingsStoreHash.Diff(hostLines, addonMismatch).Should().Equal(relAddon);
        }
        finally
        {
            ConfigDiffEngine.IgnoredXPathsByMod.Remove(modIdBar);
            ConfigDiffEngine.IgnoredXPathsByMod.Remove(modIdAddon);
        }
    }

    [Test]
    public void Overlay_NullOrEmpty_MatchesExistingOverloadByteForByte()
    {
        var root = MakeRoot(Base);
        var folderToModId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["111"] = "author.rjw",
            ["222"] = "author.other"
        };

        var expected = SettingsStoreHash.ComputeLines(root, ["999"], ["111", "222", "999"], folderToModId);
        var withNull = SettingsStoreHash.ComputeLines(root, ["999"], ["111", "222", "999"], folderToModId, null!);
        var withEmpty = SettingsStoreHash.ComputeLines(root, ["999"], ["111", "222", "999"], folderToModId, new Dictionary<string, string>());

        withNull.Should().Equal(expected);
        withEmpty.Should().Equal(expected);
        SettingsStoreHash.Pack(withNull).Should().Be(SettingsStoreHash.Pack(expected));
        SettingsStoreHash.Pack(withEmpty).Should().Be(SettingsStoreHash.Pack(expected));
    }

    [Test]
    public void Overlay_CaseInsensitiveMatch_ReplacesOrDropsWithoutDuplicateLine()
    {
        var localRoot = MakeRoot(("Config/mod_123_Foo.xml", "stale-local"));
        var tempDir = MakeRoot(("Mod_author.foo_Foo.xml", "host-overlay"));
        var tempPath = Path.Combine(tempDir, "Mod_author.foo_Foo.xml");

        // Caller dictionary intentionally uses Ordinal comparer; ComputeLines must still match case-insensitively.
        var replaceOverlay = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Config/Mod_123_Foo.xml"] = tempPath
        };
        var replaced = SettingsStoreHash.ComputeLines(localRoot, [], ["123"], null!, replaceOverlay);
        replaced.Should().HaveCount(1);
        replaced[0].Should().Be("Config/mod_123_Foo.xml\t" + SettingsStoreHash.HashFile(tempPath, "123"));

        var dropOverlay = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Config/Mod_123_Foo.xml"] = Path.Combine(tempDir, "missing.xml")
        };
        var dropped = SettingsStoreHash.ComputeLines(localRoot, [], ["123"], null!, dropOverlay);
        dropped.Should().BeEmpty();
    }
}
