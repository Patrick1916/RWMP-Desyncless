using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace Multiplayer.Common;

/// <summary>
/// Manages the Saved/ directory for standalone server durable persistence.
/// Uses atomic temp-file + rename pattern for crash safety.
/// </summary>
public class StandalonePersistence
{
    /// Where a save made by a hosting player keeps the colonies of the others
    public const string ReplayColoniesDir = "colonies";

    public string SavedDir { get; }

    private string MapsDir => Path.Combine(SavedDir, "maps");
    private string WorldPath => Path.Combine(SavedDir, "world.dat");
    private string WorldCmdsPath => Path.Combine(SavedDir, "world_cmds.dat");
    private string SessionPath => Path.Combine(SavedDir, "session.dat");
    private string ColoniesDir => Path.Combine(SavedDir, "colonies");
    private string InfoPath => Path.Combine(SavedDir, "info.xml");
    private string StatePath => Path.Combine(SavedDir, "state.bin");

    public StandalonePersistence(string baseDir)
    {
        SavedDir = Path.Combine(baseDir, "Saved");
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(SavedDir);
        Directory.CreateDirectory(MapsDir);
    }

    public bool HasValidState()
    {
        return File.Exists(WorldPath);
    }

    /// <summary>
    /// Seed the Saved/ directory from a save.zip (replay format).
    /// </summary>
    public void SeedFromSaveZip(string zipPath)
    {
        EnsureDirectories();

        using var zip = ZipFile.OpenRead(zipPath);

        // World save
        var worldEntry = zip.GetEntry("world/000_save");
        if (worldEntry != null)
        {
            var worldBytes = ReadEntry(worldEntry);
            AtomicWrite(WorldPath, Compress(worldBytes));
        }

        // World commands
        var worldCmdsEntry = zip.GetEntry("world/000_cmds");
        if (worldCmdsEntry != null)
            AtomicWrite(WorldCmdsPath, ReadEntry(worldCmdsEntry));

        // Map saves and commands
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("maps/")) continue;

            var parts = entry.FullName.Replace("maps/", "").Split('_');
            if (parts.Length < 3) continue;

            if (!int.TryParse(parts[1], out int mapId)) continue;

            if (entry.FullName.EndsWith("_save"))
                AtomicWrite(Path.Combine(MapsDir, $"{mapId}.dat"), Compress(ReadEntry(entry)));
            else if (entry.FullName.EndsWith("_cmds"))
                AtomicWrite(Path.Combine(MapsDir, $"{mapId}_cmds.dat"), ReadEntry(entry));
        }

        foreach (var entry in zip.Entries)
            if (entry.FullName.StartsWith(ReplayColoniesDir + "/") && entry.Name.Length > 0)
                WriteColony(Colony.Deserialize(ReadEntry(entry)));

        // Info/metadata
        var infoEntry = zip.GetEntry("info");
        if (infoEntry != null)
        {
            var infoBytes = ReadEntry(infoEntry);
            AtomicWrite(InfoPath, infoBytes);

            try
            {
                WritePersistedTick(GetLatestTick(ReplayInfo.Read(infoBytes)));
            }
            catch (Exception e)
            {
                ServerLog.Error($"Failed to seed persisted tick from info.xml: {e.Message}");
            }
        }

        // Session data (empty for replay format, but create the file)
        AtomicWrite(SessionPath, Array.Empty<byte>());

        ServerLog.Log($"Seeded Saved/ directory from {zipPath}");
    }

    /// <summary>
    /// Prepare a server to run the world in the Saved/ directory, seeding it from the save if there is none yet.
    /// </summary>
    /// <returns>False if there is neither</returns>
    public bool TryLoadWorld(MultiplayerServer server, string saveZipPath)
    {
        if (!HasValidState())
        {
            if (!File.Exists(saveZipPath))
                return false;

            ServerLog.Log($"Seeding Saved/ directory from {saveZipPath}...");
            SeedFromSaveZip(saveZipPath);
        }

        var info = LoadInto(server);
        if (info != null)
        {
            server.settings.gameName = info.name;
            server.worldData.hostFactionId = info.playerFaction;
            if (server.settings.multifaction && info.spectatorFaction == 0)
                ServerLog.Error("Multifaction is enabled but the save doesn't contain spectator faction id.");
            server.worldData.spectatorFactionId = info.spectatorFaction;

            if (info.separateColonies && !server.settings.separateColonies)
            {
                ServerLog.Log("Enabling separateColonies because the save was made with it.");
                server.settings.separateColonies = true;
            }
        }

        if (server.colonies.Enabled)
            LoadColonies(server);

        return true;
    }

    /// <summary>
    /// Load persisted state into WorldData and return ReplayInfo if available.
    /// </summary>
    public ReplayInfo? LoadInto(MultiplayerServer server)
    {
        if (!File.Exists(WorldPath))
            return null;

        server.worldData.savedGame = File.ReadAllBytes(WorldPath);

        server.worldData.sessionData = File.Exists(SessionPath) ? File.ReadAllBytes(SessionPath) : Array.Empty<byte>();

        // Load maps
        if (Directory.Exists(MapsDir))
        {
            foreach (var mapFile in Directory.GetFiles(MapsDir, "*.dat"))
            {
                var fileName = Path.GetFileNameWithoutExtension(mapFile);
                if (fileName.EndsWith("_cmds")) continue;

                if (int.TryParse(fileName, out int mapId))
                {
                    server.worldData.mapData[mapId] = File.ReadAllBytes(mapFile);

                    var cmdsPath = Path.Combine(MapsDir, $"{mapId}_cmds.dat");
                    if (File.Exists(cmdsPath))
                    {
                        server.worldData.mapCmds[mapId] = ScheduledCommand.DeserializeCmds(File.ReadAllBytes(cmdsPath))
                            .Select(ScheduledCommand.Serialize).ToList();
                    }
                    else
                    {
                        server.worldData.mapCmds[mapId] = new List<byte[]>();
                    }
                }
            }
        }

        // Load world commands
        if (File.Exists(WorldCmdsPath))
        {
            server.worldData.mapCmds[-1] = ScheduledCommand.DeserializeCmds(File.ReadAllBytes(WorldCmdsPath))
                .Select(ScheduledCommand.Serialize).ToList();
        }
        else
        {
            server.worldData.mapCmds[-1] = new List<byte[]>();
        }

        // Load replay info for metadata
        ReplayInfo? info = null;
        if (File.Exists(InfoPath))
        {
            try { info = ReplayInfo.Read(File.ReadAllBytes(InfoPath)); }
            catch (Exception e) { ServerLog.Error($"Failed to read info.xml: {e.Message}"); }
        }

        var loadedTick = ReadPersistedTick() ?? GetLatestTick(info);
        server.gameTimer = loadedTick;
        server.startingTimer = loadedTick;
        server.worldData.standaloneWorldSnapshot.tick = loadedTick;

        foreach (var mapId in server.worldData.mapData.Keys)
        {
            server.worldData.standaloneMapSnapshots[mapId] = new StandaloneMapSnapshotState
            {
                tick = loadedTick,
            };
        }

        ServerLog.Log($"Loaded state from Saved/ directory ({server.worldData.mapData.Count} maps) at tick {loadedTick}");
        return info;
    }

    public void WriteJoinPoint(WorldData worldData, int tick)
    {
        EnsureDirectories();

        if (worldData.savedGame != null)
            AtomicWrite(WorldPath, worldData.savedGame);

        AtomicWrite(SessionPath, worldData.sessionData ?? Array.Empty<byte>());
        AtomicWrite(WorldCmdsPath, SerializeStoredCmds(worldData.mapCmds.GetValueOrDefault(ScheduledCommand.Global) ?? []));

        var currentMapIds = worldData.mapData.Keys.ToHashSet();
        DeleteStaleMapFiles(currentMapIds);

        foreach (var (mapId, mapData) in worldData.mapData)
        {
            AtomicWrite(Path.Combine(MapsDir, $"{mapId}.dat"), mapData);
            AtomicWrite(
                Path.Combine(MapsDir, $"{mapId}_cmds.dat"),
                SerializeStoredCmds(worldData.mapCmds.GetValueOrDefault(mapId) ?? []));
        }

        WritePersistedTick(tick);
    }

    public void WriteColony(Colony colony)
    {
        EnsureDirectories();
        Directory.CreateDirectory(ColoniesDir);
        AtomicWrite(ColonyPath(colony.slot, colony.username), Compress(colony.Serialize()));
    }

    // Usernames only consist of letters, digits and underscores
    private string ColonyPath(int slot, string username) => Path.Combine(ColoniesDir, $"{slot}_{username}.dat");

    /// There must never be two files for the same slot
    public void RenameColony(Colony colony, string username)
    {
        if (File.Exists(ColonyPath(colony.slot, colony.username)))
            File.Move(ColonyPath(colony.slot, colony.username), ColonyPath(colony.slot, username));
    }

    private string RemovedColoniesDir => Path.Combine(SavedDir, "removed_colonies");

    /// Takes the colony out of the world but keeps its file
    public void RetireColony(Colony colony)
    {
        var path = ColonyPath(colony.slot, colony.username);
        if (!File.Exists(path)) return;

        Directory.CreateDirectory(RemovedColoniesDir);
        File.Move(path, Path.Combine(RemovedColoniesDir, Path.GetFileName(path)), overwrite: true);
    }

    public void LoadColonies(MultiplayerServer server)
    {
        if (Directory.Exists(RemovedColoniesDir))
            foreach (var path in Directory.GetFiles(RemovedColoniesDir, "*.dat"))
                if (int.TryParse(Path.GetFileName(path).Split('_')[0], out var slot))
                    server.colonies.ReserveSlot(slot);

        if (!Directory.Exists(ColoniesDir)) return;

        foreach (var path in Directory.GetFiles(ColoniesDir, "*.dat"))
        {
            using var stream = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            using var data = new MemoryStream();
            stream.CopyTo(data);
            server.colonies.Add(Colony.Deserialize(data.ToArray()));
        }

        ServerLog.Log($"Loaded {server.colonies.All.Count} colonies");
    }

    /// <summary>
    /// Write an accepted map snapshot to disk atomically.
    /// </summary>
    public void WriteMapSnapshot(int mapId, byte[] compressedMapData)
    {
        EnsureDirectories();
        AtomicWrite(Path.Combine(MapsDir, $"{mapId}.dat"), compressedMapData);
    }

    /// <summary>
    /// Write an accepted world snapshot to disk atomically.
    /// </summary>
    public void WriteWorldSnapshot(byte[] compressedWorldData, byte[] sessionData, int tick)
    {
        EnsureDirectories();
        AtomicWrite(WorldPath, compressedWorldData);
        AtomicWrite(SessionPath, sessionData);
        WritePersistedTick(tick);
    }

    /// <summary>
    /// Cleanup any leftover .tmp files from interrupted writes.
    /// </summary>
    public void CleanupTempFiles()
    {
        if (!Directory.Exists(SavedDir)) return;

        foreach (var tmp in Directory.GetFiles(SavedDir, "*.tmp", SearchOption.AllDirectories))
        {
            try
            {
                File.Delete(tmp);
                ServerLog.Detail($"Cleaned up leftover temp file: {tmp}");
            }
            catch (Exception e)
            {
                ServerLog.Error($"Failed to clean temp file {tmp}: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Atomic write: write to .tmp, then replace/rename over the target.
    /// </summary>
    private static void AtomicWrite(string targetPath, byte[] data)
    {
        var tmpPath = targetPath + ".tmp";
        File.WriteAllBytes(tmpPath, data);

        if (File.Exists(targetPath))
            File.Replace(tmpPath, targetPath, destinationBackupFileName: null);
        else
            File.Move(tmpPath, targetPath);
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] Compress(byte[] input)
    {
        using var result = new MemoryStream();
        using (var gz = new GZipStream(result, CompressionMode.Compress))
        {
            gz.Write(input, 0, input.Length);
            gz.Flush();
        }
        return result.ToArray();
    }

    private void DeleteStaleMapFiles(HashSet<int> currentMapIds)
    {
        if (!Directory.Exists(MapsDir))
            return;

        foreach (var path in Directory.GetFiles(MapsDir, "*.dat"))
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            var mapIdText = fileName.EndsWith("_cmds") ? fileName[..^5] : fileName;
            if (int.TryParse(mapIdText, out var mapId) && !currentMapIds.Contains(mapId))
                File.Delete(path);
        }
    }

    private void WritePersistedTick(int tick)
    {
        AtomicWrite(StatePath, BitConverter.GetBytes(tick));
    }

    private int? ReadPersistedTick()
    {
        if (!File.Exists(StatePath))
            return null;

        var data = File.ReadAllBytes(StatePath);
        return data.Length >= sizeof(int) ? BitConverter.ToInt32(data, 0) : null;
    }

    private static int GetLatestTick(ReplayInfo? info)
    {
        if (info?.sections.Count > 0)
        {
            var section = info.sections.Last();
            return Math.Max(section.start, section.end);
        }

        return 0;
    }

    private static byte[] SerializeStoredCmds(List<byte[]> cmds)
    {
        var writer = new ByteWriter();
        writer.WriteInt32(cmds.Count);
        foreach (var cmd in cmds)
            writer.WritePrefixedBytes(cmd);
        return writer.ToArray();
    }
}
