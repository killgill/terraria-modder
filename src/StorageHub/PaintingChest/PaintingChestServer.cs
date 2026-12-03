using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using TerrariaModder.Core.Logging;
using TerrariaModder.Core.Net;

namespace StorageHub.PaintingChest
{
    /// <summary>
    /// Server-authoritative Mysterious Chest capacity.
    ///
    /// The capacity level used to live only in each client's local config, so on a dedicated
    /// server the server-side chests stayed at the vanilla 40 slots and every deposit / sync
    /// was clamped to 40. The server now owns the level:
    ///   - clients send "chest_level" (query) and "chest_upgrade" (payload: target level)
    ///     over the existing StorageRequest channel;
    ///   - the server persists the level in its own worlds/&lt;world&gt;/world.json, resizes its
    ///     own Main.chest entries, and broadcasts "storagehub_chestlevel" to every client.
    ///
    /// All Terraria access goes through reflection against the server's own assembly
    /// (TerrariaServer on a dedicated server), because touching Terraria.Main from
    /// Terraria.exe on TerrariaServer.exe throws TypeInitializationException.
    /// </summary>
    internal static class PaintingChestServer
    {
        public const string OP_QUERY = "chest_level";
        public const string OP_UPGRADE = "chest_upgrade";
        public const string LEVEL_BROADCAST = "storagehub_chestlevel";

        private const int MaxLevel = PaintingChestProgression.MaxMultiplayerLevel;

        private static readonly object _lock = new object();
        private static ILogger _log;
        private static string _modFolder;
        private static string _loadedWorld;
        private static int _level;

        private static bool _reflectionResolved;
        private static FieldInfo _mainChest;
        private static FieldInfo _mainTile;
        private static FieldInfo _mainWorldName;

        public static void Initialize(ILogger log, string modFolder)
        {
            _log = log;
            _modFolder = modFolder;
            Reset();
        }

        /// <summary>Forget the loaded world so the next request reloads and re-applies capacity.</summary>
        public static void Reset()
        {
            lock (_lock)
            {
                _loadedWorld = null;
                _level = 0;
            }
        }

        /// <summary>A client asks for the current level (sent on join and after placing a chest).</summary>
        public static void HandleQuery(int callerSlot)
        {
            int level;
            lock (_lock)
            {
                if (!EnsureLoaded()) return;
                // Re-apply on every query so chests placed since the last query are resized too.
                ApplyCapacity();
                level = _level;
            }
            NetSync.SendServerCommandResponseTo(callerSlot, LEVEL_BROADCAST, level.ToString());
        }

        /// <summary>A client paid for the next tier and asks the server to apply it.</summary>
        public static void HandleUpgrade(int callerSlot, string payload)
        {
            if (!int.TryParse(payload, out int target))
            {
                NetSync.SendStorageResponseTo(callerSlot, false, OP_UPGRADE, "invalid upgrade level");
                return;
            }

            int level;
            bool changed = false;
            lock (_lock)
            {
                if (!EnsureLoaded())
                {
                    NetSync.SendStorageResponseTo(callerSlot, false, OP_UPGRADE, "server world not ready");
                    return;
                }

                if (target > MaxLevel)
                {
                    NetSync.SendStorageResponseTo(callerSlot, false, OP_UPGRADE,
                        $"Mysterious Chest is limited to {PaintingChestProgression.GetCapacity(MaxLevel)} slots in multiplayer");
                    NetSync.SendServerCommandResponseTo(callerSlot, LEVEL_BROADCAST, _level.ToString());
                    return;
                }

                // Only accept the next level. A request for a level the server already has
                // (another player upgraded first) just resyncs the caller.
                if (target == _level + 1)
                {
                    _level = target;
                    SaveLevel();
                    ApplyCapacity();
                    changed = true;
                }
                else if (target > _level + 1)
                {
                    level = _level;
                    NetSync.SendStorageResponseTo(callerSlot, false, OP_UPGRADE,
                        $"Mysterious Chest upgrade rejected: server is at level {level}");
                    NetSync.SendServerCommandResponseTo(callerSlot, LEVEL_BROADCAST, level.ToString());
                    return;
                }
                level = _level;
            }

            if (changed)
            {
                _log?.Info($"[PaintingChestServer] Slot {callerSlot} upgraded Mysterious Chest to level {level} ({PaintingChestProgression.GetCapacity(level)} slots)");
                NetSync.BroadcastServerCommandResponse(LEVEL_BROADCAST, level.ToString());
            }
            else
            {
                NetSync.SendServerCommandResponseTo(callerSlot, LEVEL_BROADCAST, level.ToString());
            }
        }

        // ── World / persistence ─────────────────────────────────────────────────

        private static bool EnsureLoaded()
        {
            ResolveReflection();
            string world = null;
            try { world = _mainWorldName?.GetValue(null) as string; } catch { }
            if (string.IsNullOrEmpty(world))
            {
                _log?.Warn("[PaintingChestServer] World name unavailable — cannot load Mysterious Chest level");
                return false;
            }

            if (world == _loadedWorld) return true;

            _loadedWorld = world;
            _level = LoadLevel();
            _log?.Info($"[PaintingChestServer] World '{world}': Mysterious Chest level {_level}");
            ApplyCapacity();
            return true;
        }

        private static string GetLevelPath()
        {
            // Same file and format as StorageHubConfig's world-shared config, so a level saved
            // by an earlier singleplayer/H&P session on this machine carries over.
            return Path.Combine(_modFolder ?? "", "worlds", SanitizeFileName(_loadedWorld), "world.json");
        }

        private static int LoadLevel()
        {
            try
            {
                var path = GetLevelPath();
                if (!File.Exists(path)) return 0;
                var m = Regex.Match(File.ReadAllText(path), @"""paintingChestLevel""\s*:\s*(\d+)");
                if (m.Success && int.TryParse(m.Groups[1].Value, out int lvl))
                    return Math.Max(0, Math.Min(MaxLevel, lvl));
            }
            catch (Exception ex) { _log?.Warn($"[PaintingChestServer] Failed to load level: {ex.Message}"); }
            return 0;
        }

        private static void SaveLevel()
        {
            try
            {
                var path = GetLevelPath();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, "{\n  \"paintingChestLevel\": " + _level + "\n}\n");
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception ex) { _log?.Error($"[PaintingChestServer] Failed to save level: {ex.Message}"); }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "unknown";
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder();
            foreach (var c in name)
                sb.Append(Array.IndexOf(invalid, c) < 0 ? c : '_');
            return sb.ToString();
        }

        // ── Chest resizing (reflection, server assembly) ─────────────────────────

        private static void ResolveReflection()
        {
            if (_reflectionResolved) return;
            _reflectionResolved = true;

            Assembly asm = null;
            if (Environment.GetEnvironmentVariable("TERRARIA_MODDER_DEDSERV") == "1")
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.GetName().Name == "TerrariaServer") { asm = a; break; }
                }
            }
            else
            {
                asm = typeof(Terraria.Chest).Assembly;
            }

            var mainType = asm?.GetType("Terraria.Main");
            const BindingFlags S = BindingFlags.Public | BindingFlags.Static;
            _mainChest = mainType?.GetField("chest", S);
            _mainTile = mainType?.GetField("tile", S);
            _mainWorldName = mainType?.GetField("worldName", S);
            _log?.Info($"[PaintingChestServer] Reflection: asm={asm?.GetName().Name} chest={_mainChest != null} tile={_mainTile != null} worldName={_mainWorldName != null}");
        }

        /// <summary>Grow every Mysterious Chest on this server to the current level's capacity.</summary>
        private static void ApplyCapacity()
        {
            int capacity = PaintingChestProgression.GetCapacity(_level);
            Array chests;
            object tiles;
            try
            {
                chests = _mainChest?.GetValue(null) as Array;
                tiles = _mainTile?.GetValue(null);
            }
            catch { return; }
            if (chests == null || tiles == null) return;

            int resized = 0;
            int multiplayerLimit = PaintingChestProgression.GetCapacity(MaxLevel);
            for (int i = 0; i < chests.Length; i++)
            {
                object chest = chests.GetValue(i);
                if (chest == null) continue;
                try
                {
                    int x = Convert.ToInt32(GetMember(chest, "x"));
                    int y = Convert.ToInt32(GetMember(chest, "y"));
                    if (!IsOurChestTile(tiles, x, y)) continue;

                    int maxItems = Convert.ToInt32(GetMember(chest, "maxItems"));
                    if (maxItems > multiplayerLimit)
                        _log?.Warn($"[PaintingChestServer] Chest {i} has {maxItems} slots, above the multiplayer limit of {multiplayerLimit}; slots past 256 will not sync");

                    // Levels only go up, so never shrink here (protects stored items).
                    if (maxItems >= capacity) continue;

                    var resize = chest.GetType().GetMethod("Resize",
                        BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
                    if (resize == null)
                    {
                        _log?.Warn("[PaintingChestServer] Chest.Resize(int) not found on server assembly");
                        return;
                    }
                    resize.Invoke(chest, new object[] { capacity });
                    resized++;
                }
                catch (Exception ex) { _log?.Debug($"[PaintingChestServer] Resize failed for chest {i}: {ex.Message}"); }
            }

            if (resized > 0)
                _log?.Info($"[PaintingChestServer] Resized {resized} Mysterious Chests to {capacity} slots");
        }

        private static bool IsOurChestTile(object tiles, int x, int y)
        {
            object tile = null;
            if (tiles is Array arr && arr.Rank == 2)
            {
                if (x < 0 || y < 0 || x >= arr.GetLength(0) || y >= arr.GetLength(1)) return false;
                tile = arr.GetValue(x, y);
            }
            else
            {
                var indexer = tiles.GetType().GetProperty("Item", new[] { typeof(int), typeof(int) });
                tile = indexer?.GetValue(tiles, new object[] { x, y });
            }
            if (tile == null) return false;

            var active = tile.GetType().GetMethod("active", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (active != null && !(bool)active.Invoke(tile, null)) return false;

            int type = Convert.ToInt32(GetMember(tile, "type"));
            int frameX = Convert.ToInt32(GetMember(tile, "frameX"));
            return type == PaintingChestManager.TILE_TYPE && frameX / 36 == PaintingChestManager.OUR_PLACE_STYLE;
        }

        private static object GetMember(object obj, string name)
        {
            var t = obj.GetType();
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            if (f != null) return f.GetValue(obj);
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanRead) return p.GetValue(obj);
            throw new MissingMemberException(t.FullName, name);
        }
    }
}
