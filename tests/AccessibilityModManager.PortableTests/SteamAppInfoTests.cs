using System.Buffers.Binary;
using System.Text;
using AccessibilityModManager.Infrastructure.Detection;

namespace AccessibilityModManager.PortableTests;

public sealed class SteamAppInfoTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "amm-appinfo-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadsTheSingleWindowsDefaultLaunchExecutable(bool stringTable)
    {
        Write(stringTable,
            (10, Launches(("Other.exe", null, "windows"))),
            (20, Launches(
                (@"exe\Game.exe", null, null),
                ("game.sh", "default", "linux"),
                (@"exe\Game.exe", "default", "windows"),
                ("Editor.exe", "option1", "windows"))));

        Assert.Equal("exe/Game.exe", SteamAppInfo.LaunchExecutable(root, "20"));
        Assert.Equal("Other.exe", SteamAppInfo.LaunchExecutable(root, "10"));
        Assert.Null(SteamAppInfo.LaunchExecutable(root, "30"));
    }

    [Fact]
    public void ReadsAnUnspecifiedTypeEntryOnlyWithoutADefaultOne()
    {
        Write(true,
            (10, Launches(("Stub.exe", "none", "windows"), ("Editor.exe", "option1", "windows"))),
            (20, Launches(("Tool.exe", "none", "windows"), ("Game.exe", "default", "windows"))),
            (30, Launches(("A.exe", "none", "windows"), ("B.exe", "none", null))),
            (40, Launches(("game.sh", "none", "linux"))));

        Assert.Equal("Stub.exe", SteamAppInfo.LaunchExecutable(root, "10"));
        Assert.Equal("Game.exe", SteamAppInfo.LaunchExecutable(root, "20"));
        Assert.Null(SteamAppInfo.LaunchExecutable(root, "30"));
        Assert.Null(SteamAppInfo.LaunchExecutable(root, "40"));
    }

    [Fact]
    public void AmbiguousOrDamagedCacheGivesNoExecutable()
    {
        Write(true, (20, Launches(("A.exe", "default", "windows"), ("B.exe", null, "windows"))));
        Assert.Null(SteamAppInfo.LaunchExecutable(root, "20"));

        var path = Path.Combine(root, "appcache", "appinfo.vdf");
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);
        Assert.Null(SteamAppInfo.LaunchExecutable(root, "20"));
    }

    [Fact]
    public void ReadsTheShardedCacheOfCurrentSteamClients()
    {
        // 454650 and 20 fall in different shards; 30 shares a shard with neither and has no file.
        WriteShards(
            (454650, Launches(("START.exe", "default", "windows"), ("Tool.exe", "option1", "windows"))),
            (20, Launches((@"exe\Game.exe", null, null))),
            (21, Launches(("Other.exe", "default", "windows"))));
        // An old single cache left beside the shards is not read: Steam deletes it after converting.
        Write(true, (454650, Launches(("Old.exe", "default", "windows"))));

        Assert.Equal("START.exe", SteamAppInfo.LaunchExecutable(root, "454650"));
        Assert.Equal("exe/Game.exe", SteamAppInfo.LaunchExecutable(root, "20"));
        Assert.Equal("Other.exe", SteamAppInfo.LaunchExecutable(root, "21"));
        Assert.Null(SteamAppInfo.LaunchExecutable(root, "30"));
    }

    [Fact]
    public void ADamagedShardGivesNoExecutable()
    {
        WriteShards((454650, Launches(("START.exe", "default", "windows"))));
        var path = Path.Combine(root, "appcache", "appinfo", $"appinfo_{SteamAppInfo.Shard(454650):x2}.vdf");
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..(bytes.Length - 10)]);
        Assert.Null(SteamAppInfo.LaunchExecutable(root, "454650"));

        bytes[24] = 0xFF; // string table size beyond the file
        File.WriteAllBytes(path, bytes);
        Assert.Null(SteamAppInfo.LaunchExecutable(root, "454650"));
    }

    [Theory]
    [InlineData(454650u, 0x0Du)]
    [InlineData(1462040u, 0x7Cu)]
    [InlineData(1984270u, 0xF5u)]
    public void TheShardOfAnAppFollowsSteamsHash(uint appId, uint expected) =>
        // Shard files in which a December 2026 Steam client stored these apps.
        Assert.Equal(expected, SteamAppInfo.Shard(appId));

    [Fact]
    public void ReadsAnInstalledSteamClientCache()
    {
        // AMM_STEAM_APPINFO=<steam root>|<app id>|<expected executable>
        var check = Environment.GetEnvironmentVariable("AMM_STEAM_APPINFO")?.Split('|');
        if (check is not { Length: 3 }) return;
        Assert.Equal(check[2], SteamAppInfo.LaunchExecutable(check[0], check[1]));
    }

    private static Node Launches(params (string Exe, string? Type, string? Os)[] entries) =>
        Branch("appinfo", Branch("config", new Node("launch", null, entries.Select((entry, index) =>
        {
            var fields = new List<Node> { Leaf("executable", entry.Exe) };
            if (entry.Type is not null) fields.Add(Leaf("type", entry.Type));
            if (entry.Os is not null) fields.Add(Branch("config", Leaf("oslist", entry.Os)));
            return new Node(index.ToString(), null, fields);
        }).ToList())));

    private sealed record Node(string Key, string? Text, List<Node>? Children);

    private static Node Leaf(string key, string text) => new(key, text, null);

    private static Node Branch(string key, params Node[] children) => new(key, null, [.. children]);

    private void Write(bool stringTable, params (uint AppId, Node Root)[] apps) =>
        WriteCache(root, stringTable, apps);

    /// <summary>Writes a Steam app cache in which <paramref name="appId"/> launches one Windows program.</summary>
    /// <param name="menuChoice">Another program Steam offers in a menu.</param>
    internal static void WriteWindowsLaunch(string steamRoot, uint appId, string executable,
        string? menuChoice = null) =>
        WriteCache(steamRoot, false, (appId, menuChoice is null
            ? Launches((executable, "default", "windows"))
            : Launches((executable, "default", "windows"), (menuChoice, "option1", "windows"))));

    /// <summary>Writes appinfo.vdf version 29 (key string table) or 28 (inline keys).</summary>
    private static void WriteCache(string steamRoot, bool stringTable, params (uint AppId, Node Root)[] apps)
    {
        var strings = new List<string>();
        var body = new MemoryStream();
        foreach (var (appId, node) in apps)
        {
            var kv = new MemoryStream();
            WriteNode(kv, node, stringTable, strings);
            kv.WriteByte(0x08);
            var header = new byte[4 + 4 + 8 + 20 + 4 + 20];
            WriteUInt(body, appId);
            WriteUInt(body, (uint)(header.Length + kv.Length));
            body.Write(header);
            body.Write(kv.ToArray());
        }
        WriteUInt(body, 0);

        var file = new MemoryStream();
        WriteUInt(file, stringTable ? 0x07564429u : 0x07564428u);
        WriteUInt(file, 1);
        if (stringTable)
        {
            var tableOffset = 16 + body.Length;
            var offset = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(offset, tableOffset);
            file.Write(offset);
        }
        file.Write(body.ToArray());
        if (stringTable)
        {
            WriteUInt(file, (uint)strings.Count);
            foreach (var value in strings) WriteCString(file, value);
        }
        Directory.CreateDirectory(Path.Combine(steamRoot, "appcache"));
        File.WriteAllBytes(Path.Combine(steamRoot, "appcache", "appinfo.vdf"), file.ToArray());
    }

    /// <summary>
    /// Writes format 2A shard files, each holding its apps: header, index (entries with summary
    /// fields after the first 16 bytes), key string table, then each app's SHA-1 and binary VDF.
    /// </summary>
    private void WriteShards(params (uint AppId, Node Root)[] apps)
    {
        var directory = Path.Combine(root, "appcache", "appinfo");
        Directory.CreateDirectory(directory);
        foreach (var shard in apps.GroupBy(app => SteamAppInfo.Shard(app.AppId)))
        {
            var strings = new List<string>();
            var index = new MemoryStream();
            var data = new MemoryStream();
            foreach (var (appId, node) in shard)
            {
                var kv = new MemoryStream();
                WriteNode(kv, node, true, strings);
                kv.WriteByte(0x08);
                var summary = new byte[37]; // change number .. type fields, as a real entry carries
                WriteUInt(index, appId);
                WriteUInt(index, (uint)data.Length);
                WriteUInt(index, (uint)(20 + kv.Length));
                WriteUInt(index, (uint)summary.Length);
                index.Write(summary);
                data.Write(new byte[20]);
                data.Write(kv.ToArray());
            }
            var table = new MemoryStream();
            foreach (var value in strings) WriteCString(table, value);

            var file = new MemoryStream();
            WriteUInt(file, 0x0756442A);
            WriteUInt(file, 1);
            WriteUInt(file, shard.Key);
            WriteUInt(file, 256);
            WriteUInt(file, (uint)shard.Count());
            WriteUInt(file, (uint)index.Length);
            WriteUInt(file, (uint)strings.Count);
            WriteUInt(file, (uint)table.Length);
            WriteUInt(file, (uint)data.Length);
            WriteUInt(file, 0);
            WriteUInt(file, 0);
            file.Write(index.ToArray());
            file.Write(table.ToArray());
            file.Write(data.ToArray());
            File.WriteAllBytes(Path.Combine(directory, $"appinfo_{shard.Key:x2}.vdf"), file.ToArray());
        }
    }

    private static void WriteNode(Stream stream, Node node, bool stringTable, List<string> strings)
    {
        stream.WriteByte(node.Text is not null ? (byte)0x01 : (byte)0x00);
        if (stringTable)
        {
            var index = strings.IndexOf(node.Key);
            if (index < 0)
            {
                index = strings.Count;
                strings.Add(node.Key);
            }
            WriteUInt(stream, (uint)index);
        }
        else
        {
            WriteCString(stream, node.Key);
        }
        if (node.Text is not null)
        {
            WriteCString(stream, node.Text);
            return;
        }
        foreach (var child in node.Children!) WriteNode(stream, child, stringTable, strings);
        stream.WriteByte(0x08);
    }

    private static void WriteUInt(Stream stream, uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteCString(Stream stream, string value)
    {
        stream.Write(Encoding.UTF8.GetBytes(value));
        stream.WriteByte(0);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }
}
