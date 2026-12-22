using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace MyPanel.Core.Engine;

/// <summary>
/// 极简 MongoDB 客户端：只实现 OP_MSG 的 hello / createUser / updateUser 三个命令，
/// 用来在面板里把「用户名 / 密码」同步成 MongoDB 真正的管理员账号。
/// 不引入第三方驱动：面板坚持零第三方 NuGet 依赖，MongoDB 官方 zip 又不带 mongosh。
/// </summary>
public static class MongoCredentials
{
    private static readonly Random Rng = new();

    /// <summary>连接 127.0.0.1:port（无认证阶段），创建或更新管理员账号。失败抛出异常。</summary>
    public static async Task<(bool Ok, string Error)> UpsertAdminAsync(
        int port, string userName, string password, CancellationToken ct = default)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync("127.0.0.1", port, cts.Token).ConfigureAwait(false);
            using var stream = client.GetStream();

            // 先握手，兼容要求先 hello 才接受 OP_MSG 的现代版本
            await SendCommandAsync(stream, Doc(("hello", 1), ("$db", "admin")), cts.Token).ConfigureAwait(false);

            var create = Doc(
                ("createUser", userName),
                ("pwd", password),
                ("roles", new object[] { new BsonDoc(Doc(("role", "root"), ("db", "admin"))) }),
                ("$db", "admin"));
            var (ok, error) = await SendCommandAsync(stream, create, cts.Token).ConfigureAwait(false);
            if (ok) return (true, "");

            // 用户已存在（或其它原因创建失败）时改用 updateUser，同时把角色补成 root
            var update = Doc(
                ("updateUser", userName),
                ("pwd", password),
                ("roles", new object[] { new BsonDoc(Doc(("role", "root"), ("db", "admin"))) }),
                ("$db", "admin"));
            var (updated, updateError) = await SendCommandAsync(stream, update, cts.Token).ConfigureAwait(false);
            return updated ? (true, "") : (false, updateError.Length > 0 ? updateError : error);
        }
        catch (OperationCanceledException) { return (false, "连接 MongoDB 超时"); }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static async Task<(bool Ok, string Error)> SendCommandAsync(
        NetworkStream stream, byte[] document, CancellationToken ct)
    {
        var body = new byte[4 + 1 + document.Length];
        BinaryPrimitives.WriteInt32LittleEndian(body, 0);          // flagBits
        body[4] = 0;                                                // section kind 0 = body
        document.CopyTo(body, 5);
        var header = new byte[16];
        var total = 16 + body.Length;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), total);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), unchecked((int)Interlocked.Increment(ref _requestId)));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12, 4), 2013); // OP_MSG
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        var lenBytes = new byte[4];
        await stream.ReadExactlyAsync(lenBytes, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
        if (length < 16 || length > 32 * 1024 * 1024) throw new InvalidDataException("MongoDB 响应长度异常");
        var response = new byte[length];
        lenBytes.CopyTo(response, 0);
        await stream.ReadExactlyAsync(response.AsMemory(4, length - 4), ct).ConfigureAwait(false);
        var opCode = BinaryPrimitives.ReadInt32LittleEndian(response.AsSpan(12, 4));
        var offset = 16;
        if (opCode == 2013)
        {
            offset += 4; // flagBits
            if (offset >= length) return (false, "MongoDB 响应为空");
            if (response[offset] != 0) return (false, "不支持的 MongoDB 响应段");
            offset++;
        }
        else if (opCode == 2012)
        {
            offset += 4 + 8 + 4; // 旧 OP_REPLY：flags + cursorId + startingFrom
        }
        else
        {
            return (false, $"不支持的 MongoDB 响应类型 {opCode}");
        }
        var reply = ParseDocument(response, offset, out _);
        var ok = reply.TryGetValue("ok", out var okValue) && okValue is double d ? d != 0 : okValue is int i && i != 0;
        var errmsg = reply.TryGetValue("errmsg", out var message) ? message as string ?? "" : "";
        return (ok, errmsg);
    }

    private static long _requestId;

    // ---------- BSON 编码 ----------

    private sealed record BsonDoc(byte[] Bytes);

    private static byte[] Doc(params (string Key, object? Value)[] fields)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[4]); // 占位长度
        foreach (var (key, value) in fields)
        {
            WriteElement(ms, key, value);
        }
        ms.WriteByte(0);
        var bytes = ms.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes, bytes.Length);
        return bytes;
    }

    private static void WriteElement(Stream s, string key, object? value)
    {
        switch (value)
        {
            case null:
                s.WriteByte(0x0A);
                WriteCString(s, key);
                return;
            case string text:
                s.WriteByte(0x02);
                WriteCString(s, key);
                var utf8 = Encoding.UTF8.GetBytes(text);
                WriteInt32(s, utf8.Length + 1);
                s.Write(utf8);
                s.WriteByte(0);
                return;
            case bool b:
                s.WriteByte(0x08);
                WriteCString(s, key);
                s.WriteByte((byte)(b ? 1 : 0));
                return;
            case int n:
                s.WriteByte(0x10);
                WriteCString(s, key);
                WriteInt32(s, n);
                return;
            case long l:
                s.WriteByte(0x12);
                WriteCString(s, key);
                WriteInt64(s, l);
                return;
            case double d:
                s.WriteByte(0x01);
                WriteCString(s, key);
                Span<byte> buffer = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleLittleEndian(buffer, d);
                s.Write(buffer);
                return;
            case BsonDoc nested:
                s.WriteByte(0x03);
                WriteCString(s, key);
                s.Write(nested.Bytes);
                return;
            case object[] array:
                s.WriteByte(0x04);
                WriteCString(s, key);
                var items = new (string, object?)[array.Length];
                for (var i = 0; i < array.Length; i++) items[i] = (i.ToString(), array[i]);
                s.Write(Doc(items));
                return;
            default:
                throw new NotSupportedException("不支持的 BSON 值类型：" + value.GetType().Name);
        }
    }

    private static void WriteInt32(Stream s, int value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, value);
        s.Write(b);
    }

    private static void WriteInt64(Stream s, long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, value);
        s.Write(b);
    }

    private static void WriteCString(Stream s, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        s.Write(bytes);
        s.WriteByte(0);
    }

    // ---------- BSON 解码（只取顶层字段值） ----------

    private static Dictionary<string, object> ParseDocument(byte[] data, int offset, out int end)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        var length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
        end = offset + length;
        var p = offset + 4;
        while (p < end - 1)
        {
            var type = data[p++];
            var key = ReadCString(data, ref p);
            var value = ReadValue(data, ref p, type);
            if (key.Length > 0 && value is not null) result[key] = value;
        }
        return result;
    }

    private static string ReadCString(byte[] data, ref int p)
    {
        var start = p;
        while (p < data.Length && data[p] != 0) p++;
        var text = Encoding.UTF8.GetString(data, start, p - start);
        p++;
        return text;
    }

    private static object? ReadValue(byte[] data, ref int p, byte type)
    {
        switch (type)
        {
            case 0x01:
                var d = BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(p, 8));
                p += 8;
                return d;
            case 0x02:
            case 0x0D:
            case 0x0E:
                var len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p, 4));
                p += 4;
                var s = Encoding.UTF8.GetString(data, p, Math.Max(0, len - 1));
                p += len;
                return s;
            case 0x03:
            case 0x04:
                ParseDocument(data, p, out var docEnd);
                p = docEnd;
                return null;
            case 0x05:
                var blen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p, 4));
                p += 5 + blen;
                return null;
            case 0x06:
            case 0x0A:
                return null;
            case 0x07:
                p += 12;
                return null;
            case 0x08:
                return data[p++] != 0;
            case 0x09:
            case 0x11:
                p += 8;
                return null;
            case 0x0B:
                ReadCString(data, ref p);
                ReadCString(data, ref p);
                return null;
            case 0x0C:
                var slen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p, 4));
                p += 4 + slen + 12;
                return null;
            case 0x0F:
                var wlen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p, 4));
                p += wlen;
                return null;
            case 0x10:
                var i32 = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p, 4));
                p += 4;
                return i32;
            case 0x12:
                var i64 = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(p, 8));
                p += 8;
                return i64;
            case 0x13:
                p += 16;
                return null;
            case 0xFF:
            case 0x7F:
                return null;
            default:
                throw new InvalidDataException("未知 BSON 类型 0x" + type.ToString("X2"));
        }
    }
}
