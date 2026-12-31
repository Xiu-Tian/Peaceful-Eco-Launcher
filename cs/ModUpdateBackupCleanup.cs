using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Geode.Core;

namespace Pel
{
    internal static partial class ModUpdates
    {
        // Keep receipts outside the game tree. Neither a modpack nor an old directory
        // with a plausible name is evidence that PEL owns a particular file.
        private static void RetainLatestBackup(Plan plan, List<Entry> selected, string backup, bool registrySaved)
        {
            string parent = Path.Combine(Path.GetFullPath(plan.Root), ".pel-mod-update-backups");
            string batch = Path.GetFileName(backup);
            if (string.IsNullOrEmpty(Store.RecoveryDir) || !ValidBackupBatch(batch)
                || !string.Equals(backup, Path.Combine(parent, batch), StringComparison.OrdinalIgnoreCase)) return;
            using var current = new ModpackContentPath.PinnedDirectory(backup);
            string scope = U.Sha1Hex(Json.Stringify(new[] { parent, plan.GameDir, plan.Id, plan.Mc, plan.Loader }));
            string directory = Path.Combine(Store.RecoveryDir, "mod-update-backups");
            using var pinned = new ModpackContentPath.PinnedDirectory(directory, create: true);
            string index = Path.Combine(directory, scope + ".json");
            bool exists = File.Exists(index);
            var slots = new Dictionary<string, object>(StringComparer.Ordinal);
            if (exists)
            {
                using var input = File.OpenRead(index);
                ModpackContentPath.VerifyHandle(input.SafeFileHandle, index, false);
                if (input.Length > 4 * 1024 * 1024) return;
                using var reader = new StreamReader(input, Encoding.UTF8);
                var doc = Json.Obj(Json.Parse(reader.ReadToEnd()));
                if (Json.Str(Json.Pick(doc, "pelModBackupsV1")) != scope) return;
                slots = Json.Obj(Json.Pick(doc, "slots"));
                if (slots == null) return;
            }

            var previous = new List<Dictionary<string, object>>();
            string registry = registrySaved ? BackupHash(Path.Combine(backup, "instances.json")) : "";
            foreach (var entry in selected)
            {
                if (string.IsNullOrWhiteSpace(entry.Project) || !ValidBackupFile(entry.OldName)) continue;
                // Protect the last usable rollback copy if the new backup became unreadable.
                string sha1 = BackupHash(Path.Combine(backup, entry.OldName));
                if (!string.Equals(sha1, entry.OldHash, StringComparison.OrdinalIgnoreCase)) continue;
                string key = (entry.CurseForge ? "cf/" : "mr/") + (entry.Disabled ? "off/" : "on/") + entry.Project;
                if (slots.TryGetValue(key, out var value) && Json.Obj(value) is Dictionary<string, object> old)
                    previous.Add(old);
                slots[key] = new Dictionary<string, object> {
                    { "batch", batch }, { "name", entry.OldName }, { "sha1", sha1 }, { "registry", registry } };
            }

            // Publish first: an interruption or a locked old file can leave an extra
            // backup, but must not grant a future cleanup the right to delete it.
            string temp = index + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(output, new UTF8Encoding(false)))
                writer.Write(Json.Stringify(new Dictionary<string, object> { { "pelModBackupsV1", scope }, { "slots", slots } }));
            if (exists) File.Replace(temp, index, null);
            else File.Move(temp, index);

            foreach (var old in previous)
            {
                string oldBatch = Json.Str(Json.Pick(old, "batch")), name = Json.Str(Json.Pick(old, "name"));
                if (!ValidBackupBatch(oldBatch) || oldBatch == batch || !ValidBackupFile(name)) continue;
                string dir = Path.Combine(parent, oldBatch);
                if (!DeleteBackupFile(Path.Combine(dir, name), Json.Str(Json.Pick(old, "sha1")))) continue;
                // A batch may still contain other mods' only rollback copies. Never
                // recursively remove a directory or touch an unrecorded snapshot.
                using (new ModpackContentPath.PinnedDirectory(dir))
                {
                    if (Directory.EnumerateFileSystemEntries(dir).Any(p => Path.GetFileName(p) != "instances.json")) continue;
                    string saved = Json.Str(Json.Pick(old, "registry"));
                    if (!string.IsNullOrEmpty(saved) && !DeleteBackupFile(Path.Combine(dir, "instances.json"), saved)) continue;
                }
                Directory.Delete(dir, false);
            }
        }

        private static bool ValidBackupBatch(string name) =>
            name != null && Regex.IsMatch(name, @"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{32}\z");

        private static bool ValidBackupFile(string name) =>
            !string.IsNullOrWhiteSpace(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && Regex.IsMatch(name, @"\.jar(?:\.pel|\.disabled)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static string BackupHash(string path)
        {
            using var stream = File.OpenRead(path);
            ModpackContentPath.VerifyHandle(stream.SafeFileHandle, path, false);
            using var hash = SHA1.Create();
            return U.Hex(hash.ComputeHash(stream));
        }

        private static bool DeleteBackupFile(string path, string expected) =>
            ManagedCleanupFile.TryDelete(path, DateTime.MaxValue, stream =>
            {
                using var hash = SHA1.Create();
                return U.Hex(hash.ComputeHash(stream)) == expected;
            });
    }
}
