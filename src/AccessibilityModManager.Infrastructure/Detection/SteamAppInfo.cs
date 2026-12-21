using System.Buffers.Binary;
using System.Text;

namespace AccessibilityModManager.Infrastructure.Detection;

/// <summary>
/// Reads the executable Steam itself launches for a game from Steam's binary app cache. Steam
/// clients from December 2026 on keep it in 256 shard files, <c>appcache/appinfo/appinfo_XX.vdf</c>
/// (format 2A), and delete the single <c>appcache/appinfo.vdf</c> of earlier clients (formats 27
/// to 29), which is read when there are no shards. Only a single, unambiguous Windows default
/// launch entry is returned, or a single entry of unspecified type when the game has no default
/// one; anything else, including an unreadable cache, returns null.
/// </summary>
public static class SteamAppInfo
{
    private const uint Version27 = 0x07564427;
    private const uint Version28 = 0x07564428;
    private const uint Version29 = 0x07564429;
    private const uint Version2A = 0x0756442A;
    private const int ShardHeaderBytes = 44;
    private const int ShardEntryBytes = 16;
    private const long MaxFileBytes = 512L * 1024 * 1024;
    private const int MaxDepth = 32;

    /// <param name="unlessListed">
    /// A game-relative program. When any of the game's launch entries names it, including the extra
    /// choices Steam offers in a menu, the result is null.
    /// </param>
    public static string? LaunchExecutable(string steamRoot, string appId, string? unlessListed = null)
    {
        if (!uint.TryParse(appId, out var wanted) || wanted == 0) return null;
        var shards = Path.Combine(steamRoot, "appcache", "appinfo");
        var path = Directory.Exists(shards)
            ? Path.Combine(shards, $"appinfo_{Shard(wanted):x2}.vdf")
            : Path.Combine(steamRoot, "appcache", "appinfo.vdf");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes) return null;
            var data = File.ReadAllBytes(path);
            return data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == Version2A
                ? FindInShard(data, wanted, unlessListed)
                : Find(data, wanted, unlessListed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   ArgumentException or IndexOutOfRangeException or FormatException)
        {
            return null;
        }
    }

    internal static string? Find(byte[] data, uint wanted, string? unlessListed = null)
    {
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (magic is not (Version27 or Version28 or Version29)) return null;
        var offset = 8;
        string[]? strings = null;
        if (magic == Version29)
        {
            var table = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(8));
            if (table < 16 || table >= data.Length) return null;
            strings = ReadStringTable(data, (int)table);
            offset = 16;
        }
        var header = 4 + 4 + 8 + 20 + 4 + (magic == Version27 ? 0 : 20);
        while (offset + 8 <= data.Length)
        {
            var appId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
            if (appId == 0) return null;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
            if (size < header || offset + 8L + size > data.Length) return null;
            if (appId == wanted)
            {
                var position = offset + 8 + header;
                var root = ReadObject(data, ref position, strings, 0);
                return SingleWindowsLaunch(root, unlessListed);
            }
            offset += 8 + (int)size;
        }
        return null;
    }

    /// <summary>
    /// The shard file that holds an app: the low byte of the MurmurHash3 finalizer of its ID, as
    /// documented by xPaw/SteamAppInfo for format 2A.
    /// </summary>
    public static uint Shard(uint appId)
    {
        var hash = appId;
        hash ^= hash >> 16;
        hash *= 0x85EBCA6B;
        hash ^= hash >> 13;
        hash *= 0xC2B2AE35;
        hash ^= hash >> 16;
        return hash & 0xFF;
    }

    /// <summary>
    /// Reads one format 2A shard: a 44-byte header, an index of variable-length entries, a key
    /// string table and the data. Each index entry starts with the app ID, its data's offset from
    /// the start of the data, the data's size and the size of the entry's remaining fields. Each
    /// data entry is a 20-byte SHA-1 of the binary VDF followed by that VDF.
    /// </summary>
    internal static string? FindInShard(byte[] data, uint wanted, string? unlessListed = null)
    {
        if (data.Length < ShardHeaderBytes || BinaryPrimitives.ReadUInt32LittleEndian(data) != Version2A) return null;
        uint Header(int field) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8 + field * 4));
        var appCount = Header(2);
        long indexSize = Header(3), stringCount = Header(4), stringTableSize = Header(5), dataSize = Header(6);
        long stringTable = ShardHeaderBytes + indexSize;
        long dataStart = stringTable + stringTableSize;
        if (dataStart + dataSize > data.Length || stringCount > stringTableSize)
            throw new FormatException("Invalid Steam app cache shard header.");
        var strings = ReadStrings(data, (int)stringTable, (int)stringCount, (int)dataStart);

        long entry = ShardHeaderBytes;
        for (var index = 0; index < appCount; index++)
        {
            if (entry + ShardEntryBytes > stringTable)
                throw new FormatException("Invalid Steam app cache shard index.");
            var span = data.AsSpan((int)entry);
            var appId = BinaryPrimitives.ReadUInt32LittleEndian(span);
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(span[8..]);
            long summary = BinaryPrimitives.ReadUInt32LittleEndian(span[12..]);
            if (appId == wanted)
            {
                if (size < 21 || offset + size > dataSize)
                    throw new FormatException("Invalid Steam app cache shard entry.");
                var position = (int)(dataStart + offset + 20);
                var root = ReadObject(data, ref position, strings, 0);
                if (position != dataStart + offset + size)
                    throw new FormatException("Steam app cache shard entry has an unexpected size.");
                return SingleWindowsLaunch(root, unlessListed);
            }
            entry += ShardEntryBytes + summary;
        }
        return null;
    }

    private static string? SingleWindowsLaunch(Dictionary<string, object> root, string? unlessListed)
    {
        if (Child(Child(Child(root, "appinfo"), "config"), "launch") is not { } launch) return null;
        // Steam writes "none" for a launch entry whose type was left unspecified. It starts such
        // an entry when the game has no default one, so those are read only in that case.
        var defaults = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unspecified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in launch.Values.OfType<Dictionary<string, object>>())
        {
            if (entry.GetValueOrDefault("executable") is not string executable ||
                string.IsNullOrWhiteSpace(executable))
                continue;
            executable = executable.Replace('\\', '/').TrimStart('/');
            if (executable.Equals(unlessListed, StringComparison.OrdinalIgnoreCase)) return null;
            var type = entry.GetValueOrDefault("type") as string;
            var config = Child(entry, "config");
            var osList = config?.GetValueOrDefault("oslist") as string;
            var executables = type is null or "" or "default" ? defaults
                : type == "none" ? unspecified : null;
            if (executables is null ||
                config?.GetValueOrDefault("betakey") is string ||
                !string.IsNullOrEmpty(osList) &&
                !osList.Split(',').Any(os => os.Trim().Equals("windows", StringComparison.OrdinalIgnoreCase)))
                continue;
            executables.Add(executable);
        }
        var chosen = defaults.Count > 0 ? defaults : unspecified;
        return chosen.Count == 1 ? chosen.Single() : null;
    }

    private static Dictionary<string, object>? Child(Dictionary<string, object>? parent, string key) =>
        parent?.GetValueOrDefault(key) as Dictionary<string, object>;

    private static string[] ReadStringTable(byte[] data, int offset)
    {
        var count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
        if (count > data.Length) throw new FormatException("Invalid Steam app cache string table.");
        return ReadStrings(data, offset + 4, (int)count, data.Length);
    }

    private static string[] ReadStrings(byte[] data, int position, int count, int end)
    {
        var strings = new string[count];
        for (var index = 0; index < count; index++)
        {
            strings[index] = ReadCString(data, ref position);
            if (position > end) throw new FormatException("Invalid Steam app cache string table.");
        }
        return strings;
    }

    private static Dictionary<string, object> ReadObject(byte[] data, ref int position, string[]? strings, int depth)
    {
        if (depth > MaxDepth) throw new FormatException("Steam app cache nesting is too deep.");
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var type = data[position++];
            if (type == 0x08) return result;
            string key;
            if (strings is null)
            {
                key = ReadCString(data, ref position);
            }
            else
            {
                var index = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position));
                position += 4;
                if (index < 0 || index >= strings.Length)
                    throw new FormatException("Invalid Steam app cache key.");
                key = strings[index];
            }
            object value;
            switch (type)
            {
                case 0x00:
                    value = ReadObject(data, ref position, strings, depth + 1);
                    break;
                case 0x01:
                    value = ReadCString(data, ref position);
                    break;
                case 0x02 or 0x03 or 0x04 or 0x06:
                    value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position));
                    position += 4;
                    break;
                case 0x07 or 0x0A:
                    value = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(position));
                    position += 8;
                    break;
                default:
                    throw new FormatException($"Unsupported Steam app cache value type {type}.");
            }
            result[key] = value;
        }
    }

    private static string ReadCString(byte[] data, ref int position)
    {
        var end = Array.IndexOf(data, (byte)0, position);
        if (end < 0) throw new FormatException("Unterminated Steam app cache string.");
        var value = Encoding.UTF8.GetString(data, position, end - position);
        position = end + 1;
        return value;
    }
}
