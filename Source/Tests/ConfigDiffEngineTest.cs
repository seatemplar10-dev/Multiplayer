using FluentAssertions;
using Multiplayer.Common;

namespace Tests;

[TestFixture]
public class ConfigDiffEngineTest
{
    [Test]
    public void CrlfWhitespaceCommentsAndOrdering_MatchCanonically()
    {
        const string hostXml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n" +
            "<SettingsBlock>\r\n" +
            "  <!-- host comment -->\r\n" +
            "  <ModSettings b=\"2\" a=\"1\" Class=\"Example.Settings\">\r\n" +
            "    <enableCombat>True</enableCombat>\r\n" +
            "    <damageScale>1.25</damageScale>\r\n" +
            "    <emptyNote></emptyNote>\r\n" +
            "  </ModSettings>\r\n" +
            "</SettingsBlock>\r\n";

        const string localXml =
            "<SettingsBlock>" +
            "<ModSettings Class=\"Example.Settings\" a=\"1\" b=\"2\">" +
            "<emptyNote />" +
            "<damageScale>1.25</damageScale>" +
            "<enableCombat>True</enableCombat>" +
            "</ModSettings>" +
            "</SettingsBlock>";

        var c1 = ConfigDiffEngine.TryCanonicalize("example.mod", "ExampleMod", hostXml);
        var c2 = ConfigDiffEngine.TryCanonicalize("example.mod", "ExampleMod", localXml);

        c1.Should().NotBeNull();
        c1.Should().Be(c2);
        ConfigDiffEngine.DiffConfig("example.mod", "ExampleMod", hostXml, localXml).Should().BeEmpty();
    }

    [Test]
    public void IgnoredLeafElements_AreStrippedBeforeCompare()
    {
        const string hostXml = """
            <SettingsBlock>
              <ModSettings Class="Example.Settings">
                <windowSizes>
                  <keys><li>Main</li></keys>
                  <values><li>(800, 600)</li></values>
                </windowSizes>
                <logUnpatchedDefs>True</logUnpatchedDefs>
                <PreviewWindowPos>(120, 80)</PreviewWindowPos>
                <loadingTimes><li>42</li></loadingTimes>
                <realSimFlag>True</realSimFlag>
              </ModSettings>
            </SettingsBlock>
            """;

        const string localXml = """
            <SettingsBlock>
              <ModSettings Class="Example.Settings">
                <windowSizes>
                  <keys><li>Main</li></keys>
                  <values><li>(1920, 1080)</li></values>
                </windowSizes>
                <logUnpatchedDefs>False</logUnpatchedDefs>
                <PreviewWindowPos>(400, 300)</PreviewWindowPos>
                <realSimFlag>True</realSimFlag>
              </ModSettings>
            </SettingsBlock>
            """;

        ConfigDiffEngine.DiffConfig("example.mod", "ExampleMod", hostXml, localXml).Should().BeEmpty();
    }

    [Test]
    public void ListItemOrder_IsPreservedAndReported()
    {
        const string hostXml = """
            <SettingsBlock>
              <ModSettings>
                <priorityList>
                  <li>Alpha</li>
                  <li>Beta</li>
                </priorityList>
              </ModSettings>
            </SettingsBlock>
            """;

        const string localXml = """
            <SettingsBlock>
              <ModSettings>
                <priorityList>
                  <li>Beta</li>
                  <li>Alpha</li>
                </priorityList>
              </ModSettings>
            </SettingsBlock>
            """;

        var c1 = ConfigDiffEngine.TryCanonicalize("example.mod", "ExampleMod", hostXml);
        var c2 = ConfigDiffEngine.TryCanonicalize("example.mod", "ExampleMod", localXml);
        c1.Should().NotBe(c2);

        var diffs = ConfigDiffEngine.DiffConfig("example.mod", "ExampleMod", hostXml, localXml);
        diffs.Should().HaveCount(2);
        diffs[0].Should().Be(new ConfigKeyDiff("SettingsBlock/ModSettings/priorityList/li[0]", ConfigDiffKind.Modified, "Alpha", "Beta"));
        diffs[1].Should().Be(new ConfigKeyDiff("SettingsBlock/ModSettings/priorityList/li[1]", ConfigDiffKind.Modified, "Beta", "Alpha"));
    }

    [Test]
    public void RealSimKeyDiff_ReportsExactPathAndValues()
    {
        const string hostXml = """
            <SettingsBlock>
              <ModSettings Class="CombatExtended.Settings">
                <ammoEnabled>True</ammoEnabled>
                <hostOnlyOption>5</hostOnlyOption>
                <windowSizes><w>100</w></windowSizes>
              </ModSettings>
            </SettingsBlock>
            """;

        const string localXml = """
            <SettingsBlock>
              <ModSettings Class="CombatExtended.Settings">
                <ammoEnabled>False</ammoEnabled>
                <localOnlyOption>9</localOnlyOption>
                <windowSizes><w>999</w></windowSizes>
              </ModSettings>
            </SettingsBlock>
            """;

        var diffs = ConfigDiffEngine.DiffConfig("ceteam.combatextended", "Controller", hostXml, localXml);
        diffs.Should().Equal(
            new ConfigKeyDiff("SettingsBlock/ModSettings/ammoEnabled", ConfigDiffKind.Modified, "True", "False"),
            new ConfigKeyDiff("SettingsBlock/ModSettings/hostOnlyOption", ConfigDiffKind.HostOnly, "5", null),
            new ConfigKeyDiff("SettingsBlock/ModSettings/localOnlyOption", ConfigDiffKind.LocalOnly, null, "9")
        );
    }

    [Test]
    public void InvalidXml_FallsBackToRawStringComparison()
    {
        ConfigDiffEngine.TryCanonicalize("m", "f", "<not-valid").Should().BeNull();
        ConfigDiffEngine.DiffConfig("m", "f", "<not-valid", "<not-valid").Should().BeEmpty();

        var diffs = ConfigDiffEngine.DiffConfig("m", "f", "<broken-a", "<broken-b");
        diffs.Should().ContainSingle();
        diffs[0].Should().Be(new ConfigKeyDiff("<raw>", ConfigDiffKind.Modified, "<broken-a", "<broken-b"));
    }

    [Test]
    public void ConfigsMatch_FiltersIgnoredModsOnBothSides()
    {
        var remote = new[]
        {
            new ConfigEntry("ilyvion.loadingprogress", "LoadingProgress", "<SettingsBlock><ModSettings><lastLoadingModHash>111</lastLoadingModHash></ModSettings></SettingsBlock>"),
            new ConfigEntry("example.sim", "SimMod", "<SettingsBlock><ModSettings><rate>2</rate><logUnpatchedDefs>True</logUnpatchedDefs></ModSettings></SettingsBlock>"),
        };

        var local = new[]
        {
            new ConfigEntry("example.sim", "SimMod", "<SettingsBlock>\r\n<ModSettings>\r\n<rate>2</rate>\r\n<logUnpatchedDefs>False</logUnpatchedDefs>\r\n</ModSettings>\r\n</SettingsBlock>"),
        };

        ConfigDiffEngine.ConfigsMatch(remote, local, ["ilyvion.loadingprogress"]).Should().BeTrue();
    }
}
