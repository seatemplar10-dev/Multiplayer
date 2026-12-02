using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace Multiplayer.Common;

public enum ConfigDiffKind
{
    Modified,
    HostOnly,
    LocalOnly
}

public readonly record struct ConfigKeyDiff(
    string KeyPath,
    ConfigDiffKind Kind,
    string? HostValue,
    string? LocalValue);

public readonly record struct ConfigEntry(
    string ModId,
    string FileName,
    string? Contents);

public readonly record struct ConfigFileDiff(
    string ModId,
    string FileName,
    ConfigDiffKind Status,
    List<ConfigKeyDiff> KeyDiffs);

/// <summary>
/// Canonical XML normalizer and structural key-level differ for RimWorld mod config sync (SyncConfigs v2)
/// and SettingsStoreHash (row 512). Pure BCL (System + System.Xml.Linq) so Common, Client, and Tests share it.
/// </summary>
public static class ConfigDiffEngine
{
    public static readonly HashSet<string> IgnoredLeafElementNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowSizes",
        "logUnpatchedDefs",
        "PreviewWindowSize",
        "PreviewWindowPos",
        "ToolbarWindowPos",
        "loadingTimes",
        "lastLoadingModHash",
        "pawnPortraitSize",
        "recentColors",
        "tileBrushFavoriteKeys",
        "gizmoPos",
        "panelPos",
        "panelSize",
        "AboutFileLastWriteTimeUtcTicks",
        "lastSeenVersion",
        "lastSeenUpdateNoticeVersion",
    };

    public static readonly Dictionary<string, HashSet<string>> IgnoredXPathsByMod = new(StringComparer.OrdinalIgnoreCase);

    private static readonly XmlReaderSettings SafeReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
    };

    /// <summary>
    /// Parses and canonicalizes RimWorld settings XML: strips comments/PI/whitespace/CRLF, removes ignored UI/log
    /// leaf elements and mod-specific XPaths, sorts attributes and unique-named non-&lt;li&gt; child elements while
    /// preserving &lt;li&gt; order. Returns null if the input is empty or not valid XML.
    /// </summary>
    public static string? TryCanonicalize(string? modId, string? fileName, string? rawXml)
    {
        var root = TryParseAndNormalize(modId, rawXml);
        return root?.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Computes key-level diffs between host and local XML config contents using canonical equivalence.
    /// Falls back to exact string comparison if either side is not valid XML.
    /// </summary>
    public static List<ConfigKeyDiff> DiffConfig(string? modId, string? fileName, string? hostXml, string? localXml)
    {
        var diffs = new List<ConfigKeyDiff>();
        if (string.Equals(hostXml, localXml, StringComparison.Ordinal))
            return diffs;

        var hostRoot = TryParseAndNormalize(modId, hostXml);
        var localRoot = TryParseAndNormalize(modId, localXml);

        if (hostRoot == null || localRoot == null)
        {
            if (hostXml == null && localXml != null)
                diffs.Add(new ConfigKeyDiff("<raw>", ConfigDiffKind.LocalOnly, null, localXml));
            else if (hostXml != null && localXml == null)
                diffs.Add(new ConfigKeyDiff("<raw>", ConfigDiffKind.HostOnly, hostXml, null));
            else if (!string.Equals(hostXml ?? string.Empty, localXml ?? string.Empty, StringComparison.Ordinal))
                diffs.Add(new ConfigKeyDiff("<raw>", ConfigDiffKind.Modified, hostXml, localXml));
            return diffs;
        }

        if (string.Equals(
                hostRoot.ToString(SaveOptions.DisableFormatting),
                localRoot.ToString(SaveOptions.DisableFormatting),
                StringComparison.Ordinal))
        {
            return diffs;
        }

        if (hostRoot.Name != localRoot.Name)
        {
            diffs.Add(new ConfigKeyDiff(
                hostRoot.Name.LocalName,
                ConfigDiffKind.Modified,
                SummarizeElement(hostRoot),
                SummarizeElement(localRoot)));
            return diffs;
        }

        DiffElements(hostRoot, localRoot, hostRoot.Name.LocalName, diffs);
        return diffs;
    }

    /// <summary>
    /// Compares two config sets canonically after filtering out ignoredModIds on BOTH sides.
    /// </summary>
    public static bool ConfigsMatch(
        IEnumerable<ConfigEntry> remote,
        IEnumerable<ConfigEntry> local,
        ICollection<string>? ignoredModIds = null)
    {
        return DiffConfigSets(remote, local, ignoredModIds).Count == 0;
    }

    /// <summary>
    /// Returns file- and key-level differences between remote (host) and local config sets,
    /// filtering ignoredModIds on BOTH sides and skipping files that match canonically.
    /// </summary>
    public static List<ConfigFileDiff> DiffConfigSets(
        IEnumerable<ConfigEntry> remote,
        IEnumerable<ConfigEntry> local,
        ICollection<string>? ignoredModIds = null)
    {
        var ignored = ignoredModIds != null && ignoredModIds.Count > 0
            ? new HashSet<string>(ignoredModIds, StringComparer.OrdinalIgnoreCase)
            : null;

        var remoteMap = BuildMap(remote, ignored);
        var localMap = BuildMap(local, ignored);

        var result = new List<ConfigFileDiff>();
        var allKeys = new HashSet<string>(remoteMap.Keys, StringComparer.OrdinalIgnoreCase);
        allKeys.UnionWith(localMap.Keys);

        foreach (var key in allKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            bool inRemote = remoteMap.TryGetValue(key, out var r);
            bool inLocal = localMap.TryGetValue(key, out var l);

            if (inRemote && !inLocal)
            {
                result.Add(new ConfigFileDiff(r.ModId, r.FileName, ConfigDiffKind.HostOnly, new List<ConfigKeyDiff>()));
            }
            else if (!inRemote && inLocal)
            {
                result.Add(new ConfigFileDiff(l.ModId, l.FileName, ConfigDiffKind.LocalOnly, new List<ConfigKeyDiff>()));
            }
            else if (inRemote && inLocal)
            {
                var keyDiffs = DiffConfig(r.ModId, r.FileName, r.Contents, l.Contents);
                if (keyDiffs.Count > 0)
                    result.Add(new ConfigFileDiff(r.ModId, r.FileName, ConfigDiffKind.Modified, keyDiffs));
            }
        }

        return result;
    }

    private static Dictionary<string, ConfigEntry> BuildMap(IEnumerable<ConfigEntry> entries, HashSet<string>? ignored)
    {
        var map = new Dictionary<string, ConfigEntry>(StringComparer.OrdinalIgnoreCase);
        if (entries == null) return map;

        foreach (var entry in entries)
        {
            if (ignored != null && !string.IsNullOrEmpty(entry.ModId) && ignored.Contains(entry.ModId))
                continue;

            var key = $"{entry.ModId}/{entry.FileName}";
            map[key] = entry;
        }

        return map;
    }

    private static XElement? TryParseAndNormalize(string? modId, string? rawXml)
    {
        if (string.IsNullOrWhiteSpace(rawXml))
            return null;

        XDocument doc;
        try
        {
            using var sr = new StringReader(rawXml);
            using var reader = XmlReader.Create(sr, SafeReaderSettings);
            doc = XDocument.Load(reader, LoadOptions.None);
        }
        catch (Exception)
        {
            return null;
        }

        if (doc.Root == null)
            return null;

        HashSet<string>? modIgnoredXPaths = null;
        if (!string.IsNullOrEmpty(modId))
            IgnoredXPathsByMod.TryGetValue(modId, out modIgnoredXPaths);

        NormalizeElement(doc.Root, doc.Root.Name.LocalName, null, modIgnoredXPaths);
        return doc.Root;
    }

    private static void NormalizeElement(
        XElement element,
        string fullPath,
        string? relPath,
        HashSet<string>? modIgnoredXPaths)
    {
        // Strip any remaining comments or processing instructions defensively
        foreach (var node in element.Nodes().Where(n => n is XComment or XProcessingInstruction).ToList())
            node.Remove();

        // Sort attributes deterministically
        if (element.HasAttributes)
        {
            var sortedAttrs = element.Attributes()
                .OrderBy(a => a.Name.NamespaceName, StringComparer.Ordinal)
                .ThenBy(a => a.Name.LocalName, StringComparer.Ordinal)
                .ToList();
            element.RemoveAttributes();
            foreach (var attr in sortedAttrs)
                element.Add(attr);
        }

        var children = element.Elements().ToList();
        if (children.Count == 0)
        {
            // Normalize leaf text (CRLF -> LF) and make empty leaf elements consistently self-closing
            var textNodes = element.Nodes().OfType<XText>().ToList();
            if (textNodes.Count > 0)
            {
                string combined = string.Concat(textNodes.Select(t => t.Value))
                    .Replace("\r\n", "\n")
                    .Replace('\r', '\n');
                element.RemoveNodes();
                if (combined.Length > 0)
                    element.Add(new XText(combined));
            }
            else if (!element.IsEmpty)
            {
                // Make empty non-self-closing tags (<foo></foo>) consistently self-closing (<foo />)
                element.RemoveNodes();
            }
            return;
        }

        // Remove ignored children and recursively normalize kept children
        var kept = new List<XElement>(children.Count);
        foreach (var child in children)
        {
            string childName = child.Name.LocalName;
            string childFullPath = $"{fullPath}/{childName}";
            string childRelPath = relPath == null ? childName : $"{relPath}/{childName}";

            if (IsIgnoredElement(childName, childFullPath, childRelPath, modIgnoredXPaths))
            {
                child.Remove();
                continue;
            }

            NormalizeElement(child, childFullPath, childRelPath, modIgnoredXPaths);
            kept.Add(child);
        }

        // Sort children ONLY when none is <li> and all child names are unique (preserves <li> and duplicate sequence order)
        if (kept.Count > 1 && CanSortChildren(kept))
        {
            var sorted = kept
                .OrderBy(c => c.Name.NamespaceName, StringComparer.Ordinal)
                .ThenBy(c => c.Name.LocalName, StringComparer.Ordinal)
                .ToList();
            element.RemoveNodes();
            foreach (var child in sorted)
                element.Add(child);
        }
        else if (kept.Count == 0)
        {
            element.RemoveNodes();
        }
    }

    private static bool IsIgnoredElement(
        string localName,
        string fullPath,
        string relPath,
        HashSet<string>? modIgnoredXPaths)
    {
        if (IgnoredLeafElementNames.Contains(localName))
            return true;

        if (modIgnoredXPaths == null || modIgnoredXPaths.Count == 0)
            return false;

        if (modIgnoredXPaths.Contains(fullPath) || modIgnoredXPaths.Contains(relPath))
            return true;

        // Also match paths relative to ModSettings/
        const string modSettingsPrefix = "ModSettings/";
        if (relPath.StartsWith(modSettingsPrefix, StringComparison.OrdinalIgnoreCase)
            && modIgnoredXPaths.Contains(relPath.Substring(modSettingsPrefix.Length)))
            return true;

        return false;
    }

    private static bool CanSortChildren(List<XElement> children)
    {
        var seen = new HashSet<XName>();
        for (int i = 0; i < children.Count; i++)
        {
            var name = children[i].Name;
            if (name.LocalName.Equals("li", StringComparison.Ordinal))
                return false;
            if (!seen.Add(name))
                return false;
        }
        return true;
    }

    private static void DiffElements(XElement hostEl, XElement localEl, string path, List<ConfigKeyDiff> diffs)
    {
        // Diff attributes
        var hostAttrs = hostEl.Attributes().ToDictionary(a => a.Name, a => a.Value);
        var localAttrs = localEl.Attributes().ToDictionary(a => a.Name, a => a.Value);
        var allAttrNames = new HashSet<XName>(hostAttrs.Keys);
        allAttrNames.UnionWith(localAttrs.Keys);

        foreach (var attrName in allAttrNames
                     .OrderBy(n => n.NamespaceName, StringComparer.Ordinal)
                     .ThenBy(n => n.LocalName, StringComparer.Ordinal))
        {
            bool inHost = hostAttrs.TryGetValue(attrName, out var hv);
            bool inLocal = localAttrs.TryGetValue(attrName, out var lv);
            string attrPath = $"{path}/@{attrName.LocalName}";

            if (inHost && !inLocal)
                diffs.Add(new ConfigKeyDiff(attrPath, ConfigDiffKind.HostOnly, hv, null));
            else if (!inHost && inLocal)
                diffs.Add(new ConfigKeyDiff(attrPath, ConfigDiffKind.LocalOnly, null, lv));
            else if (inHost && inLocal && !string.Equals(hv, lv, StringComparison.Ordinal))
                diffs.Add(new ConfigKeyDiff(attrPath, ConfigDiffKind.Modified, hv, lv));
        }

        var hostChildren = hostEl.Elements().ToList();
        var localChildren = localEl.Elements().ToList();

        if (hostChildren.Count == 0 && localChildren.Count == 0)
        {
            if (!string.Equals(hostEl.Value, localEl.Value, StringComparison.Ordinal))
                diffs.Add(new ConfigKeyDiff(path, ConfigDiffKind.Modified, hostEl.Value, localEl.Value));
            return;
        }

        if (hostChildren.Count == 0 || localChildren.Count == 0)
        {
            diffs.Add(new ConfigKeyDiff(path, ConfigDiffKind.Modified, SummarizeElement(hostEl), SummarizeElement(localEl)));
            return;
        }

        // Key-mapped children (unique-named, no <li>) vs ordered sequence (<li> or duplicates)
        if (CanSortChildren(hostChildren) && CanSortChildren(localChildren))
        {
            var hostMap = hostChildren.ToDictionary(c => c.Name);
            var localMap = localChildren.ToDictionary(c => c.Name);
            var allNames = new HashSet<XName>(hostMap.Keys);
            allNames.UnionWith(localMap.Keys);

            foreach (var name in allNames
                         .OrderBy(n => n.NamespaceName, StringComparer.Ordinal)
                         .ThenBy(n => n.LocalName, StringComparer.Ordinal))
            {
                string childPath = $"{path}/{name.LocalName}";
                bool inHost = hostMap.TryGetValue(name, out var hc);
                bool inLocal = localMap.TryGetValue(name, out var lc);

                if (inHost && !inLocal)
                    diffs.Add(new ConfigKeyDiff(childPath, ConfigDiffKind.HostOnly, SummarizeElement(hc!), null));
                else if (!inHost && inLocal)
                    diffs.Add(new ConfigKeyDiff(childPath, ConfigDiffKind.LocalOnly, null, SummarizeElement(lc!)));
                else if (inHost && inLocal)
                    DiffElements(hc!, lc!, childPath, diffs);
            }
        }
        else
        {
            int max = Math.Max(hostChildren.Count, localChildren.Count);
            for (int i = 0; i < max; i++)
            {
                if (i < hostChildren.Count && i < localChildren.Count)
                {
                    var hc = hostChildren[i];
                    var lc = localChildren[i];
                    if (hc.Name == lc.Name)
                    {
                        DiffElements(hc, lc, $"{path}/{hc.Name.LocalName}[{i}]", diffs);
                    }
                    else
                    {
                        diffs.Add(new ConfigKeyDiff(
                            $"{path}[{i}]",
                            ConfigDiffKind.Modified,
                            SummarizeElement(hc),
                            SummarizeElement(lc)));
                    }
                }
                else if (i < hostChildren.Count)
                {
                    var hc = hostChildren[i];
                    diffs.Add(new ConfigKeyDiff(
                        $"{path}/{hc.Name.LocalName}[{i}]",
                        ConfigDiffKind.HostOnly,
                        SummarizeElement(hc),
                        null));
                }
                else
                {
                    var lc = localChildren[i];
                    diffs.Add(new ConfigKeyDiff(
                        $"{path}/{lc.Name.LocalName}[{i}]",
                        ConfigDiffKind.LocalOnly,
                        null,
                        SummarizeElement(lc)));
                }
            }
        }
    }

    private static string SummarizeElement(XElement el) =>
        el.HasElements ? el.ToString(SaveOptions.DisableFormatting) : el.Value;
}
