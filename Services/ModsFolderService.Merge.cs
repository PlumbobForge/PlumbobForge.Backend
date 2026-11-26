using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using PlumbobForge.Backend.Database;
using S3ForgeTools.Utils;

namespace PlumbobForge.Backend.Services;

// "Merge my Mods folder per creator": CacheBuilderService merges each creator folder into its own bundle in
// Mods/Cache/ModsByCreator. While a file's content is in a bundle the file is renamed to "<name>.merged", so the game
// does not load it twice. ".merged" files count as on everywhere else; the user's switch and the configuration still
// decide with ".disabled" (a merged file that goes off becomes "<name>.disabled" and its bundle is rebuilt).
public partial class ModsFolderService
{
    public const string ModsByCreatorFolderName = "ModsByCreator";

    public string GetModsByCreatorPath()
    {
        string mods = GetModsFolderPath();
        return string.IsNullOrEmpty(mods) ? string.Empty : Path.Combine(mods, "Cache", ModsByCreatorFolderName);
    }

    // Puts ".merged" on exactly the given items (when they are on) and takes it off every other Mods file.
    public async Task<ApplyResult> SetMergedAsync(IReadOnlyCollection<long> mergedIds, CancellationToken ct = default)
    {
        await ScanLock.WaitAsync(ct);
        try
        {
            var ids = mergedIds as ISet<long> ?? mergedIds.ToHashSet();
            var items = await _db.EveryMetaEntity.Where(m => m.IsModsItem).ToListAsync(ct);
            int changed = 0;
            var failed = new List<string>();
            foreach (var meta in items)
            {
                if (ModsResourceCfg.IsDisabledName(meta.CompleteFileName)) continue;
                bool merged = ids.Contains(meta.Id);
                if (merged == ModsResourceCfg.IsMergedName(meta.CompleteFileName)) continue;
                if (TryRenameMerged(meta, merged)) changed++;
                else failed.Add(meta.FileName);
            }
            if (changed > 0) await _db.SaveChangesAsync(ct);
            return new ApplyResult(changed, failed);
        }
        finally
        {
            ScanLock.Release();
        }
    }

    // Every merged file loads on its own again, then the bundles go. When a file can't be renamed (the game has it
    // open) the bundles stay, so its content keeps loading; the next sync tries again.
    public async Task<ApplyResult> UnmergeAllAsync(CancellationToken ct = default)
    {
        var result = await SetMergedAsync(Array.Empty<long>(), ct);
        if (result.Failed.Count == 0)
        {
            string bundles = GetModsByCreatorPath();
            try
            {
                if (bundles.Length > 0 && Directory.Exists(bundles)) WritableFile.DeleteDirectory(bundles);
            }
            catch (Exception ex)
            {
                AppLogger.LogError($"Could not delete the creator bundles in {bundles}", ex, "ModsFolderService");
            }
        }
        return result;
    }

    // Renames the file to or from ".merged" and updates the row (not saved). False when it can't.
    private bool TryRenameMerged(MetaEntity meta, bool merged)
    {
        string current = meta.CompleteFileName;
        string plain = ModsResourceCfg.StripDisabled(current);
        string target = merged ? plain + ModsResourceCfg.MergedSuffix : plain;
        try
        {
            if (!File.Exists(current) || File.Exists(target)) return false;
            WritableFile.Move(current, target);
        }
        catch (Exception ex)
        {
            AppLogger.LogError($"Could not {(merged ? "mark" : "unmark")} merged Mods file: {current}", ex, "ModsFolderService");
            return false;
        }
        meta.CompleteFileName = target;
        return true;
    }
}
