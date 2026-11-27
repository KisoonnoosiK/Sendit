// Sendit - send items between storage racks in Schedule I
// Copyright (C) 2026 Kisoon
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

// Sendit v0.4 — simple one-way "send box" for Schedule I (IL2CPP), single-player.
// Open rack A and press F8, then open rack B and press F8: anything put in A gets moved into B, at any property.
// Items are MOVED (removed from A only after they've landed in B), never copied.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MelonLoader;
using UnityEngine;
using Il2CppScheduleOne.Storage;
using Il2CppScheduleOne.ObjectScripts;
using Il2CppScheduleOne.Persistence;
using Il2CppScheduleOne.Management;

[assembly: MelonInfo(typeof(Sendit.SenditMod), "Sendit", "0.4.1", "Kisoon")]
[assembly: MelonGame("TVGS", "Schedule I")]

namespace Sendit
{
    public sealed class SenditMod : MelonMod
    {
        private sealed class Rack { public StorageEntity Storage; public string Key; public string Label; }
        private sealed class Pair { public string From; public string To; public string FromLabel; public string ToLabel; }

        private const float MoveInterval = 1f;
        private const float RescanInterval = 5f;
        private const float SettleAfterLoad = 5f;
        private const float LinkRange = 6f;

        private readonly List<Pair> pairs = new List<Pair>();
        private Dictionary<string, Rack> racks = new Dictionary<string, Rack>(StringComparer.Ordinal);
        private readonly Dictionary<Pair, int> missingScans = new Dictionary<Pair, int>();
        private const int RemoveAfterMissedScans = 3;
        private Rack pendingFrom;          // first F8 press waiting for a destination
        private string baseDir, manifestPath, activeSave;
        private string status = "";
        private float statusUntil, readySince, nextMove, nextScan;
        private bool wasReady, showOverlay = true;

        public override void OnInitializeMelon()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            baseDir = Path.Combine(appData, "ScheduleI_Sendit");
            Directory.CreateDirectory(baseDir);
            // Carry over links made while the mod was called Ender Storage.
            try
            {
                string oldDir = Path.Combine(appData, "ScheduleI_EnderStorage");
                if (Directory.Exists(oldDir))
                    foreach (var f in Directory.GetFiles(oldDir, "sendboxes_*.txt"))
                    {
                        string dest = Path.Combine(baseDir, Path.GetFileName(f));
                        if (!File.Exists(dest)) File.Copy(f, dest);
                    }
            }
            catch (Exception e) { MelonLogger.Warning("Couldn't copy old Ender Storage links: " + e.Message); }
            MelonLogger.Msg("Sendit v0.4.1 loaded. Open rack A + F8, open rack B + F8 = send A -> B. Many racks can send to one. F8 on a sending rack = unlink. F9 = list. F11 = hide text.");
        }

        // ---------- lifecycle ----------

        private static bool GameReady(out string save)
        {
            save = null;
            if (!LoadManager.InstanceExists) return false;
            var lm = LoadManager.Instance;
            if (lm == null || !lm.IsGameLoaded || lm.IsLoading) return false;
            save = lm.LoadedGameFolderPath;
            if (string.IsNullOrEmpty(save)) return false;
            if (SaveManager.InstanceExists && SaveManager.Instance != null && SaveManager.Instance.IsSaving) return false;
            return true;
        }

        public override void OnUpdate()
        {
            bool ready = GameReady(out var save);
            if (ready && !string.Equals(save, activeSave, StringComparison.OrdinalIgnoreCase))
            {
                activeSave = save;
                manifestPath = Path.Combine(baseDir, "sendboxes_" + ShortHash(save) + ".txt");
                pairs.Clear(); missingScans.Clear(); pendingFrom = null;
                LoadManifest();
                MelonLogger.Msg("Save loaded: " + pairs.Count + " send link(s).");
            }
            if (ready && !wasReady) { readySince = Time.realtimeSinceStartup; nextScan = 0; }
            wasReady = ready;

            if (Input.GetKeyDown(KeyCode.F11)) showOverlay = !showOverlay;
            bool f8 = Input.GetKeyDown(KeyCode.F8), f9 = Input.GetKeyDown(KeyCode.F9);
            if (!ready) { if (f8 || f9) Say("Game isn't fully loaded yet. Try again in a moment."); return; }

            float now = Time.realtimeSinceStartup;
            try
            {
                if (now >= nextScan || f8 || f9)
                {
                    bool periodic = now >= nextScan;
                    nextScan = now + RescanInterval;
                    Scan();
                    if (periodic && now - readySince >= SettleAfterLoad) PruneMissing();
                }
                if (f8) PressF8();
                if (f9) ListLinks();
                if (now - readySince >= SettleAfterLoad && now >= nextMove) { nextMove = now + MoveInterval; MoveAll(); }
            }
            catch (Exception e) { Say("Error: " + e.Message); MelonLogger.Error(e.ToString()); nextMove = now + 10f; }
        }

        // ---------- finding racks (including ones at properties you're not standing in) ----------

        private static unsafe Guid ReadGuid(PlaceableStorageEntity p)
        {
            if (sizeof(Il2CppSystem.Guid) != sizeof(Guid)) return Guid.Empty;
            Il2CppSystem.Guid g = p.GUID;
            return *(Guid*)&g;
        }

        private void Scan()
        {
            var found = new Dictionary<string, Rack>(StringComparer.Ordinal);
            var dupes = new HashSet<string>(StringComparer.Ordinal);
            // includeInactive: true — racks at other properties may be switched off while you're away.
            foreach (var p in UnityEngine.Object.FindObjectsOfType<PlaceableStorageEntity>(true))
            {
                if (p == null) continue;
                var s = p.StorageEntity;
                if (s == null || s.ItemSlots == null || s.ItemSlots.Count == 0) continue;
                var id = ReadGuid(p);
                if (id == Guid.Empty) continue;
                string key = "guid:" + id.ToString("D");
                if (found.ContainsKey(key)) { dupes.Add(key); continue; }
                string where = p.ParentProperty != null ? p.ParentProperty.PropertyName : "?";
                found[key] = new Rack { Storage = s, Key = key, Label = RackName(p, s) + " @ " + where };
            }
            foreach (var d in dupes) found.Remove(d);
            racks = found;

            // Keep link labels in step with clipboard renames.
            bool renamed = false;
            foreach (var pr in pairs)
            {
                if (racks.TryGetValue(pr.From, out var f) && f.Label != pr.FromLabel) { pr.FromLabel = f.Label; renamed = true; }
                if (racks.TryGetValue(pr.To, out var t) && t.Label != pr.ToLabel) { pr.ToLabel = t.Label; renamed = true; }
            }
            if (renamed) SaveManifest();
        }

        // Drop links whose rack has been picked up / sold. Requires several misses in a row,
        // after the save has settled, so a slow load can't wipe your links.
        private void PruneMissing()
        {
            if (racks.Count == 0) return;   // scan found nothing at all: don't trust it
            var removed = new List<Pair>();
            foreach (var p in pairs.ToList())
            {
                if (racks.ContainsKey(p.From) && racks.ContainsKey(p.To)) { missingScans.Remove(p); continue; }
                int n = missingScans.TryGetValue(p, out var c) ? c + 1 : 1;
                missingScans[p] = n;
                if (n >= RemoveAfterMissedScans) { pairs.Remove(p); missingScans.Remove(p); removed.Add(p); }
            }
            if (pendingFrom != null && !racks.ContainsKey(pendingFrom.Key)) pendingFrom = null;
            if (removed.Count == 0) return;
            SaveManifest();
            foreach (var p in removed) MelonLogger.Msg("Removed link (rack no longer exists): " + p.FromLabel + " -> " + p.ToLabel);
            Say(removed.Count == 1
                ? "Removed link to/from a rack that no longer exists: " + removed[0].FromLabel + " -> " + removed[0].ToLabel
                : "Removed " + removed.Count + " links to racks that no longer exist (see log).");
        }

        // The name you give a rack with the management clipboard; falls back to its type ("Storage Rack").
        private static string RackName(PlaceableStorageEntity p, StorageEntity s)
        {
            try
            {
                var cfg = p.Configuration;
                string n = cfg != null && cfg.Name != null ? cfg.Name.Value : null;
                if (!string.IsNullOrWhiteSpace(n)) return n.Trim();
            }
            catch { /* some racks may not have a configuration yet */ }
            return s.StorageEntityName;
        }

        // ---------- F8 / F9 ----------

        private Rack FindTarget(out string why)
        {
            why = null;
            // Best: the rack whose storage menu you have open right now.
            foreach (var r in racks.Values)
                if (r.Storage.IsOpened) return r;

            // Fallback: nearest active rack to the camera.
            var cam = Camera.main;
            if (cam == null) { why = "No camera yet."; return null; }
            Rack nearest = null; float best = float.MaxValue;
            foreach (var r in racks.Values)
            {
                if (!r.Storage.gameObject.activeInHierarchy) continue;
                float d = Vector3.Distance(cam.transform.position, r.Storage.transform.position);
                if (d < best) { best = d; nearest = r; }
            }
            if (nearest != null && best <= LinkRange) return nearest;
            why = nearest == null
                ? "No storage racks found nearby. Open the rack (E) and press F8 while it's open."
                : "Open the rack (E) and press F8 while it's open. (Nearest rack: " + nearest.Label + ", " + best.ToString("0.0") + " m)";
            return null;
        }

        private void PressF8()
        {
            var closest = FindTarget(out var why);
            if (closest == null) { Say(why); return; }

            // Links belong to the SENDING rack: each rack sends to at most one place,
            // but any rack can receive from many senders.
            var outgoing = pairs.FirstOrDefault(x => x.From == closest.Key);

            if (pendingFrom == null)
            {
                if (outgoing != null)
                {
                    pairs.Remove(outgoing); SaveManifest();
                    Say("Unlinked: " + outgoing.FromLabel + " -> " + outgoing.ToLabel);
                    return;
                }
                pendingFrom = closest;
                int incoming = pairs.Count(x => x.To == closest.Key);
                Say("SEND FROM: " + closest.Label + (incoming > 0 ? " (it also receives from " + incoming + ")" : "") +
                    ". Now open the destination rack and press F8. (F8 here again cancels.)");
                return;
            }

            if (pendingFrom.Key == closest.Key) { pendingFrom = null; Say("Cancelled."); return; }
            if (LeadsTo(closest.Key, pendingFrom.Key))
            { Say("Refused: that would send items in a loop back to " + pendingFrom.Label + "."); return; }

            pairs.Add(new Pair { From = pendingFrom.Key, To = closest.Key, FromLabel = pendingFrom.Label, ToLabel = closest.Label });
            SaveManifest();
            int senders = pairs.Count(x => x.To == closest.Key);
            Say("Linked! " + pendingFrom.Label + "  ->  " + closest.Label + (senders > 1 ? "  (" + senders + " racks now send here)" : ""));
            pendingFrom = null;
        }

        // True if following send links from 'start' eventually reaches 'target'.
        private bool LeadsTo(string start, string target)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string cur = start;
            while (cur != null && seen.Add(cur))
            {
                if (cur == target) return true;
                cur = pairs.FirstOrDefault(x => x.From == cur)?.To;
            }
            return false;
        }

        private void ListLinks()
        {
            if (pairs.Count == 0) { Say("No links yet. Open rack A, press F8; open rack B, press F8. (" + racks.Count + " racks found.)"); return; }
            var lines = new List<string>();
            foreach (var grp in pairs.GroupBy(p => p.To))
            {
                var first = grp.First();
                lines.Add("-> " + first.ToLabel + (racks.ContainsKey(grp.Key) ? "" : "  (NOT FOUND - removing soon)"));
                foreach (var p in grp) lines.Add("      from " + p.FromLabel + (racks.ContainsKey(p.From) ? "" : "  (NOT FOUND - removing soon)"));
            }
            foreach (var l in lines) MelonLogger.Msg(l);
            Say(pairs.Count + " link(s), " + racks.Count + " racks found:\n" + string.Join("\n", lines), 12f);
        }

        // ---------- moving ----------

        private static int TotalQuantity(StorageEntity s)
        {
            int total = 0; var slots = s.ItemSlots;
            for (int i = 0; i < slots.Count; i++) { var sl = slots[i]; if (sl != null && sl.ItemInstance != null) total += sl.Quantity; }
            return total;
        }

        private void MoveAll()
        {
            foreach (var p in pairs)
            {
                if (!racks.TryGetValue(p.From, out var from) || !racks.TryGetValue(p.To, out var to)) continue;
                var slots = from.Storage.ItemSlots;
                for (int i = 0; i < slots.Count; i++)
                {
                    var slot = slots[i];
                    if (slot == null || slot.ItemInstance == null || slot.Quantity <= 0) continue;
                    if (slot.IsLocked || slot.IsRemovalLocked) continue;   // an employee is busy with it

                    int want = Math.Min(slot.Quantity, to.Storage.HowManyCanFit(slot.ItemInstance));
                    if (want <= 0) continue;                               // destination full for this item

                    var copy = slot.ItemInstance.GetCopy(want);
                    if (copy == null) continue;
                    int before = TotalQuantity(to.Storage);
                    to.Storage.InsertItem(copy, true);
                    int landed = TotalQuantity(to.Storage) - before;
                    // Only remove what actually arrived, so nothing is ever created or lost.
                    if (landed > 0) slot.ChangeQuantity(-Math.Min(landed, slot.Quantity), false);
                }
            }
        }

        // ---------- per-save link file ----------

        private static string ShortHash(string s)
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in s.Replace('\\', '/').TrimEnd('/').ToLowerInvariant()) { h ^= c; h *= 1099511628211UL; }
            return h.ToString("x16");
        }

        private void LoadManifest()
        {
            try
            {
                if (!File.Exists(manifestPath)) return;
                foreach (var line in File.ReadAllLines(manifestPath))
                {
                    var f = line.Split('\t');
                    if (f.Length >= 4 && f[0].StartsWith("guid:") && f[1].StartsWith("guid:"))
                        pairs.Add(new Pair { From = f[0], To = f[1], FromLabel = f[2], ToLabel = f[3] });
                }
            }
            catch (Exception e) { Say("Couldn't read links: " + e.Message); }
        }

        private void SaveManifest()
        {
            try
            {
                var lines = new List<string> { "# " + activeSave };
                foreach (var p in pairs) lines.Add(p.From + "\t" + p.To + "\t" + Clean(p.FromLabel) + "\t" + Clean(p.ToLabel));
                string tmp = manifestPath + ".tmp";
                File.WriteAllLines(tmp, lines);
                File.Move(tmp, manifestPath, true);
            }
            catch (Exception e) { Say("Couldn't save links: " + e.Message); }
        }
        private static string Clean(string s) => (s ?? "").Replace('\t', ' ').Replace('\n', ' ');

        // ---------- on-screen text ----------

        private void Say(string msg, float seconds = 6f)
        {
            status = msg; statusUntil = Time.realtimeSinceStartup + seconds;
            if (!msg.Contains("\n")) MelonLogger.Msg(msg);
        }

        public override void OnGUI()
        {
            if (!showOverlay || activeSave == null) return;
            string line = Time.realtimeSinceStartup < statusUntil ? status
                        : pendingFrom != null ? "Sendit: open the destination rack and press F8" : null;
            if (line == null) return;
            int rows = 1; foreach (char c in line) if (c == '\n') rows++;
            rows = Math.Min(rows, 30);
            float h = 12 + rows * 20;
            GUI.Box(new Rect(15, 15, 620, h), "");
            GUI.Label(new Rect(25, 21, 600, h - 8), line);
        }
    }
}
