using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using PlumbobForge.Backend.Database;

namespace PlumbobForge.Backend.Services;

public static class SetDirtyTracker
{
    public static string ComputeContentHash(string folderName, IEnumerable<MetaEntity> items)
    {
        var ordered = items.OrderBy(i => i.Id).ToList();
        var sb = new StringBuilder();
        sb.Append("DIR:").Append(folderName).Append(';');
        foreach (var item in ordered)
        {
            sb.Append(item.Id)
              .Append(':')
              .Append(item.FileName)
              .Append(':')
              .Append(item.Filehash)
              .Append(':')
              .Append(item.Enabled ? "1" : "0");
            // Only appended when set, so hashes of existing sets stay the same.
            if (item.SkipTextureOptimization) sb.Append(":NT");
            if (item.DisabledObjectCount > 0) sb.Append(":X").Append(item.DisabledObjectsStamp);
            // Such items are built into the configuration item cache, not the set's.
            if (item.ExcludedByAnyConfig) sb.Append(":CO");
            sb.Append(';');
        }

        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }

    public static string ComputeContentHash(SetsEntity set)
    {
        // The cache folder is named after the set's id, so renaming a set does not change what has to be built.
        return ComputeContentHash(CacheBuilderService.GetSetFolderName(set.Id), set.MetaEntities ?? Enumerable.Empty<MetaEntity>());
    }

    public static void UpdateDirtyState(SetsEntity set) => UpdateDirtyState(set, ComputeContentHash(set));

    private static void UpdateDirtyState(SetsEntity set, string currentHash)
    {
        set.Dirty = string.IsNullOrEmpty(set.CachedHash) || !string.Equals(set.CachedHash, currentHash, StringComparison.Ordinal);
    }

    public static async Task UpdateDirtyStatesForSetsAsync(AppDbContext db, IEnumerable<long> setIds)
    {
        var idList = setIds.Distinct().ToList();
        if (idList.Count == 0) return;

        await RefreshTrackedSetsAsync(db);
        var sets = await db.SetsEntities
            .Include(s => s.MetaEntities)
            .Where(s => idList.Contains(s.Id))
            .ToListAsync();

        foreach (var set in sets)
        {
            // Rows this session already let go of (deleted elsewhere) can still hang on the set.
            var items = (set.MetaEntities ?? Enumerable.Empty<MetaEntity>())
                .Where(m => db.Entry(m).State is not (EntityState.Detached or EntityState.Deleted));
            UpdateDirtyState(set, ComputeContentHash(CacheBuilderService.GetSetFolderName(set.Id), items));
        }
    }

    // A long-lived session keeps sets as it first read them, while rebuilds clear Dirty and store hashes in sessions of
    // their own. Setting Dirty on a copy that already reads true saves nothing, and comparing with an old hash can call
    // a changed set unchanged. Copies without unsaved changes get the current values.
    public static async Task RefreshTrackedSetsAsync(AppDbContext db)
    {
        var entries = db.ChangeTracker.Entries<SetsEntity>().Where(e => e.State == EntityState.Unchanged).ToList();
        if (entries.Count == 0) return;
        var current = await db.SetsEntities.AsNoTracking().ToDictionaryAsync(s => s.Id);
        foreach (var entry in entries)
        {
            if (entry.State != EntityState.Unchanged || !current.TryGetValue(entry.Entity.Id, out var now)) continue;
            entry.OriginalValues.SetValues(now);
            entry.CurrentValues.SetValues(now);
        }
    }

    // Straight to the database, so it counts whatever this session's copies say.
    public static async Task MarkDirtyAsync(AppDbContext db, IEnumerable<long> setIds)
    {
        var ids = setIds.Distinct().ToList();
        if (ids.Count == 0) return;
        await db.SetsEntities.Where(s => ids.Contains(s.Id)).ExecuteUpdateAsync(u => u.SetProperty(s => s.Dirty, true));
        await RefreshTrackedSetsAsync(db);
    }

    public static async Task MarkAllDirtyAsync(AppDbContext db, bool forgetHashes = false)
    {
        if (forgetHashes) await db.SetsEntities.ExecuteUpdateAsync(u => u.SetProperty(s => s.Dirty, true).SetProperty(s => s.CachedHash, (string?)null));
        else await db.SetsEntities.ExecuteUpdateAsync(u => u.SetProperty(s => s.Dirty, true));
        await RefreshTrackedSetsAsync(db);
    }
}
