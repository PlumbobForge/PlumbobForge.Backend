using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using PlumbobForge.Backend.Configuration;
using PlumbobForge.Backend.Database;
using S3ForgeTools.Utils;

namespace PlumbobForge.Backend.Services;

// "Merge my Mods folder per creator" (Settings, Library storage only, off by default).
// A creator is a top folder inside a Mods root: everything under Mods/Packages/Arro (sub-folders too) is Arro's.
// Each creator gets one bundle folder, Mods/Cache/ModsByCreator/<Root>_<Creator>, loaded from Cache/Config/Resource.cfg
// at the priority Mods/Resource.cfg gives that creator's files. Files of different creators are never merged together,
// so a conflict always points at one creator, and Merge.txt in each bundle folder lists the files it holds.
// Not merged: files straight in a root (no creator folder), Sims3Packs, lots, Sims and worlds, files the game would not
// load, and a creator with a single file. Their originals keep loading where they are.
public partial class CacheBuilderService
{
    private const string ModsByCreatorBundlePrefix = "ModsBUILD";
    private const string ModsByCreatorMarkerFile = "Merge.txt";

    private bool IsModsByCreatorActive =>
        _options.MergeModsByCreator && ModsFolderSupport.IsEnabled && !ModsFolderSupport.ModsOnly && !_options.EnableSingleSourceVault;

    private static bool IsModsByCreatorFolder(string dirName) =>
        dirName.Equals(ModsFolderService.ModsByCreatorFolderName, StringComparison.OrdinalIgnoreCase);

    // Rels: each item's path relative to Mods without ".merged", e.g. "Packages/Arro/Hair/foo.package".
    private sealed record CreatorGroup(string Creator, int Priority, string FolderName, List<MetaEntity> Items, Dictionary<long, string> Rels, string Hash);

    // Brings the creator bundles and the ".merged" names in line with the Mods folder and the setting, and returns the
    // Cache/Config/Resource.cfg lines that load the bundles. When the setting is off (or storage is Mods-only or vault)
    // every file loads on its own again and the bundles are deleted. While the game runs nothing changes.
    private async Task<List<(int Priority, string Line)>> SyncModsByCreatorAsync(Action<string>? onProgress)
    {
        if (_services?.GetService(typeof(ModsFolderService)) is not ModsFolderService mods) return new();
        string root = mods.GetModsByCreatorPath();
        if (string.IsNullOrEmpty(root)) return new();

        if (Sims3GameProcess.IsGameRunning())
        {
            return IsModsByCreatorActive ? BundleLines(root) : new();
        }

        if (!IsModsByCreatorActive)
        {
            bool anyMerged = await _db.EveryMetaEntity.AnyAsync(m => m.IsModsItem && m.CompleteFileName.EndsWith(ModsResourceCfg.MergedSuffix));
            if (!anyMerged && !Directory.Exists(root)) return new();
            var released = await mods.UnmergeAllAsync();
            if (released.Failed.Count == 0) return new();
            onProgress?.Invoke($"{released.Failed.Count} merged Mods file(s) could not be put back. Close the game and try again.");
            return BundleLines(root);
        }

        var groups = await GetCreatorGroupsAsync(mods.GetModsFolderPath());
        Directory.CreateDirectory(root);

        var mergedIds = new HashSet<long>();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (var group in groups)
        {
            index++;
            string dir = Path.Combine(root, group.FolderName);
            try
            {
                var skipped = IsBundleCurrent(dir, group.Hash)
                    ? ReadSkipped(dir)
                    : BuildCreatorBundle(dir, group, index, groups.Count, onProgress);
                keep.Add(group.FolderName);
                foreach (var item in group.Items)
                {
                    if (!skipped.Contains(group.Rels[item.Id])) mergedIds.Add(item.Id);
                }
            }
            catch (Exception ex)
            {
                // The creator's files keep loading on their own.
                onProgress?.Invoke($"Could not merge {group.Creator}: {ex.Message}");
                try { if (Directory.Exists(dir)) WritableFile.DeleteDirectory(dir); } catch { }
            }
        }

        var renamed = await mods.SetMergedAsync(mergedIds);
        if (renamed.Failed.Count > 0)
        {
            // A file that kept its old name loads twice at worst (same content, same priority), never not at all:
            // the bundles of creators that are gone stay until every file is back.
            onProgress?.Invoke($"{renamed.Failed.Count} Mods file(s) could not be renamed for merging. Close the game and try again.");
        }
        else
        {
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (keep.Contains(Path.GetFileName(dir))) continue;
                try { WritableFile.DeleteDirectory(dir); } catch { }
            }
        }
        if (renamed.Changed > 0) OnGameContentChanged();
        return BundleLines(root);
    }

    // On Mods files grouped by creator, in the order the game loads them.
    private async Task<List<CreatorGroup>> GetCreatorGroupsAsync(string modsDir)
    {
        var cfg = ModsResourceCfg.Load(modsDir);
        var items = await _db.EveryMetaEntity.Where(m => m.IsModsItem).ToListAsync();
        var candidates = new List<(MetaEntity Item, string Rel, string Creator, int Priority, int Order)>();
        foreach (var item in items)
        {
            if (ModsResourceCfg.IsDisabledName(item.CompleteFileName)) continue;
            string plain = ModsResourceCfg.StripDisabled(item.CompleteFileName);
            if (!plain.EndsWith(".package", StringComparison.OrdinalIgnoreCase)) continue;
            if (item.PackageType is PackageTypeHelper.Lot or PackageTypeHelper.Sim or PackageTypeHelper.World) continue;
            if (!File.Exists(item.CompleteFileName)) continue;
            string? rel = cfg.ToRelative(plain);
            if (rel == null) continue;
            var parts = rel.Split('/');
            if (parts.Length < 3) continue;
            var position = cfg.LoadPositionOf(rel);
            if (position == null) continue;
            var (priority, order) = position.Value;
            candidates.Add((item, rel, parts[0] + "/" + parts[1], priority, order));
        }

        var groups = new List<CreatorGroup>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in candidates
                     .GroupBy(c => (Creator: c.Creator.ToLowerInvariant(), c.Priority))
                     .OrderBy(g => g.Key.Priority).ThenBy(g => g.Key.Creator, StringComparer.Ordinal))
        {
            var ordered = g.OrderBy(c => c.Order).ThenBy(c => c.Rel, StringComparer.OrdinalIgnoreCase).ToList();
            if (ordered.Count < 2) continue;
            string creator = ordered[0].Creator;
            string name = SafeFolderName(creator.Replace('/', '_'));
            if (g.Key.Priority != SetPriorities.Default) name += $"_P{g.Key.Priority}";
            string unique = name;
            for (int n = 2; !usedNames.Add(unique); n++) unique = $"{name} ({n})";

            var hash = new StringBuilder($"v1|{creator}|{g.Key.Priority}\n");
            foreach (var c in ordered) hash.Append(c.Rel).Append('|').Append(c.Item.Filehash).Append('\n');
            string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hash.ToString())));
            groups.Add(new CreatorGroup(creator, g.Key.Priority, unique, ordered.Select(c => c.Item).ToList(),
                ordered.ToDictionary(c => c.Item.Id, c => c.Rel), digest));
        }
        return groups;
    }

    // Merges one creator's files (first file wins a resource both hold, like a set bundle) and writes Merge.txt.
    // Returns the files that could not be merged; those keep loading on their own.
    private HashSet<string> BuildCreatorBundle(string dir, CreatorGroup group, int index, int count, Action<string>? onProgress)
    {
        Sims3GameProcess.ThrowIfGameRunning(_localizer.GetString("progress.game_running_rebuild"));
        onProgress?.Invoke(_localizer.GetString("rebuilding_cache_for_set", group.Creator, index, count));
        Directory.CreateDirectory(dir);
        string marker = Path.Combine(dir, ModsByCreatorMarkerFile);
        try { WritableFile.Delete(marker); } catch { }

        var skippedFiles = new List<(string FileName, string Reason)>();
        // Texture optimisation is left out: the bundle stands in for the user's own files and should hold what they hold.
        var ctx = new MergeContext(dir, ModsByCreatorBundlePrefix, null, skippedFiles, onProgress);
        DeleteStaleNewFiles(ctx);
        MergeItems(group.Items, ctx, parallel: group.Items.Count > 10, _ => { });
        FinalizeOutput(ctx);

        var skippedNames = skippedFiles.Select(s => s.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skipped = group.Items.Where(i => skippedNames.Contains(i.FileName)).Select(i => group.Rels[i.Id]).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var text = new StringBuilder();
        text.AppendLine($"# Merged by PlumbobForge: every file of {group.Creator} in one bundle. Files are listed in merge order;");
        text.AppendLine("# when two of them hold the same resource, the first one wins.");
        text.AppendLine($"creator={group.Creator}");
        text.AppendLine($"priority={group.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        text.AppendLine($"hash={group.Hash}");
        foreach (var item in group.Items)
        {
            string key = group.Rels[item.Id];
            text.AppendLine(skipped.Contains(key) ? $"skipped={key}" : $"file={key}");
        }
        WritableFile.WriteAllText(marker, text.ToString());
        return skipped;
    }

    private static bool IsBundleCurrent(string dir, string hash)
    {
        if (!HasCurrentLayout(dir)) return false;
        var marker = ReadMarker(dir);
        return marker.TryGetValue("hash", out var values) && values.Count == 1 && values[0] == hash &&
               (Directory.GetFiles(dir, $"{ModsByCreatorBundlePrefix}*.package").Length > 0 || !marker.ContainsKey("file"));
    }

    private static HashSet<string> ReadSkipped(string dir) =>
        (ReadMarker(dir).TryGetValue("skipped", out var list) ? list : new List<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, List<string>> ReadMarker(string dir)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string path = Path.Combine(dir, ModsByCreatorMarkerFile);
        if (!File.Exists(path)) return result;
        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                if (line.StartsWith('#')) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq];
                if (!result.TryGetValue(key, out var values)) result[key] = values = new List<string>();
                values.Add(line[(eq + 1)..]);
            }
        }
        catch { }
        return result;
    }

    // One line per bundle folder on disk, at the priority it was built for.
    private static List<(int Priority, string Line)> BundleLines(string root)
    {
        var lines = new List<(int, string)>();
        if (!Directory.Exists(root)) return lines;
        foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var marker = ReadMarker(dir);
            if (!marker.TryGetValue("priority", out var p) || !int.TryParse(p[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int priority)) continue;
            lines.Add((priority, $"PackedFile \"../{ModsFolderService.ModsByCreatorFolderName}/{Path.GetFileName(dir)}/*.package\""));
        }
        return lines;
    }

    private static string SafeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) || c == '"' || c == '*' || c == '?' ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return clean.Length == 0 ? "Creator" : clean;
    }
}
