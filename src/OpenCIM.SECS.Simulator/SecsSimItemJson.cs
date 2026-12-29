using System.Text;
using System.Text.Json;
using OpenCim.Secs.Contracts;

namespace OpenCim.Secs.Simulator;

/// <summary>
/// 单键 item 树（配置与日志共用）。对象唯一的键表示类型，值表示内容：
/// <c>{"list":[...]}</c>、<c>{"ascii":"SIM"}</c>、<c>{"uint4":1001}</c> 等。
/// 不调用 SML 解析/渲染。
/// </summary>
public static class SecsSimItemJson
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static SecsItem Parse(JsonElement element, string path = "$")
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Error(path, "item 必须是对象，如 {\"ascii\":\"SIM\"}");
        }

        JsonProperty? single = null;
        foreach (var property in element.EnumerateObject())
        {
            if (single is not null)
            {
                throw Error(path, "item 对象必须恰好一个键（类型名）");
            }

            single = property;
        }

        if (single is not { } prop)
        {
            throw Error(path, "item 对象不能为空");
        }

        var valuePath = $"{path}.{prop.Name}";
        return prop.Name switch
        {
            "list" => ParseList(prop.Value, valuePath),
            "ascii" => new SecsItem(SecsItemFormat.A, ParseTextOrBytes(prop.Value, valuePath)),
            "jis8" => new SecsItem(SecsItemFormat.J, ParseTextOrBytes(prop.Value, valuePath)),
            "binary" => new SecsItem(SecsItemFormat.B, ParseBytes(prop.Value, valuePath)),
            "bool" => new SecsItem(SecsItemFormat.Boolean, ParseBooleans(prop.Value, valuePath)),
            "int1" => new SecsItem(SecsItemFormat.I1, ParseNumbers<sbyte>(prop.Value, valuePath, static (e, p) => (sbyte)CheckSigned(e, p, sbyte.MinValue, sbyte.MaxValue))),
            "int2" => new SecsItem(SecsItemFormat.I2, ParseNumbers<short>(prop.Value, valuePath, static (e, p) => (short)CheckSigned(e, p, short.MinValue, short.MaxValue))),
            "int4" => new SecsItem(SecsItemFormat.I4, ParseNumbers<int>(prop.Value, valuePath, static (e, p) => (int)CheckSigned(e, p, int.MinValue, int.MaxValue))),
            "int8" => new SecsItem(SecsItemFormat.I8, ParseNumbers<long>(prop.Value, valuePath, static (e, p) => CheckSigned(e, p, long.MinValue, long.MaxValue))),
            "uint1" => new SecsItem(SecsItemFormat.U1, ParseNumbers<byte>(prop.Value, valuePath, static (e, p) => (byte)CheckUnsigned(e, p, byte.MaxValue))),
            "uint2" => new SecsItem(SecsItemFormat.U2, ParseNumbers<ushort>(prop.Value, valuePath, static (e, p) => (ushort)CheckUnsigned(e, p, ushort.MaxValue))),
            "uint4" => new SecsItem(SecsItemFormat.U4, ParseNumbers<uint>(prop.Value, valuePath, static (e, p) => (uint)CheckUnsigned(e, p, uint.MaxValue))),
            "uint8" => new SecsItem(SecsItemFormat.U8, ParseNumbers<ulong>(prop.Value, valuePath, static (e, p) => CheckUnsigned(e, p, ulong.MaxValue))),
            "float4" => new SecsItem(SecsItemFormat.F4, ParseNumbers<float>(prop.Value, valuePath, ReadSingle)),
            "float8" => new SecsItem(SecsItemFormat.F8, ParseNumbers<double>(prop.Value, valuePath, ReadDouble)),
            "ch2" => ParseCh2(prop.Value, valuePath),
            "unknown" => ParseUnknown(prop.Value, valuePath),
            _ => throw Error(path, $"不支持的 item 类型 '{prop.Name}'；不允许 type/value 包装，请直接使用单键 item 树"),
        };
    }

    public static void Write(Utf8JsonWriter writer, SecsItem item)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(item);

        writer.WriteStartObject();
        switch (item.Format)
        {
            case SecsItemFormat.L:
                writer.WritePropertyName("list");
                writer.WriteStartArray();
                foreach (var child in item.Children)
                {
                    Write(writer, child);
                }

                writer.WriteEndArray();
                break;
            case SecsItemFormat.A:
                WriteTextOrBytes(writer, "ascii", item.Value);
                break;
            case SecsItemFormat.J:
                WriteTextOrBytes(writer, "jis8", item.Value);
                break;
            case SecsItemFormat.B:
                writer.WritePropertyName("binary");
                WriteBytes(writer, (byte[])RequireValue<byte[]>(item.Value));
                break;
            case SecsItemFormat.Boolean:
                WriteBooleanProperty(writer, item.Value);
                break;
            case SecsItemFormat.I1:
                WriteNumberProperty<sbyte>(writer, "int1", item.Value);
                break;
            case SecsItemFormat.I2:
                WriteNumberProperty<short>(writer, "int2", item.Value);
                break;
            case SecsItemFormat.I4:
                WriteNumberProperty<int>(writer, "int4", item.Value);
                break;
            case SecsItemFormat.I8:
                WriteNumberProperty<long>(writer, "int8", item.Value);
                break;
            case SecsItemFormat.U1:
                WriteNumberProperty<byte>(writer, "uint1", item.Value);
                break;
            case SecsItemFormat.U2:
                WriteNumberProperty<ushort>(writer, "uint2", item.Value);
                break;
            case SecsItemFormat.U4:
                WriteNumberProperty<uint>(writer, "uint4", item.Value);
                break;
            case SecsItemFormat.U8:
                WriteNumberProperty<ulong>(writer, "uint8", item.Value);
                break;
            case SecsItemFormat.F4:
                WriteNumberProperty<float>(writer, "float4", item.Value);
                break;
            case SecsItemFormat.F8:
                WriteNumberProperty<double>(writer, "float8", item.Value);
                break;
            case SecsItemFormat.Ch2:
                WriteCh2(writer, item);
                break;
            case SecsItemFormat.Unknown:
                WriteUnknown(writer, item);
                break;
            default:
                throw new InvalidOperationException($"不支持写出格式 {item.Format}。");
        }

        writer.WriteEndObject();
    }

    private static SecsItem ParseList(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Error(path, "list 的值必须是数组");
        }

        var children = new List<SecsItem>();
        var index = 0;
        foreach (var child in value.EnumerateArray())
        {
            children.Add(Parse(child, $"{path}[{index}]"));
            index++;
        }

        return SecsItem.List([.. children]);
    }

    private static object ParseTextOrBytes(JsonElement value, string path) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Array => ParseBytes(value, path),
        _ => throw Error(path, "值必须是字符串或 0–255 字节数组"),
    };

    private static byte[] ParseBytes(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Error(path, "值必须是 0–255 字节数组");
        }

        var length = value.GetArrayLength();
        var bytes = new byte[length];
        var index = 0;
        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var number) || number is < 0 or > 255)
            {
                throw Error($"{path}[{index}]", "字节必须是 0–255 的整数");
            }

            bytes[index] = (byte)number;
            index++;
        }

        return bytes;
    }

    private static object ParseBooleans(JsonElement value, string path)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Error(path, "bool 的值必须是 true/false 或布尔数组");
        }

        var length = value.GetArrayLength();
        if (length == 1)
        {
            throw Error(path, "多值数组长度不能为 1，请使用标量");
        }

        var values = new bool[length];
        var index = 0;
        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Error($"{path}[{index}]", "值必须是 true/false");
            }

            values[index] = element.GetBoolean();
            index++;
        }

        return values;
    }

    private static object ParseNumbers<T>(JsonElement value, string path, Func<JsonElement, string, T> parse)
        where T : struct
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            return parse(value, path);
        }

        var length = value.GetArrayLength();
        if (length == 1)
        {
            throw Error(path, "多值数组长度不能为 1，请使用标量");
        }

        var values = new T[length];
        var index = 0;
        foreach (var element in value.EnumerateArray())
        {
            values[index] = parse(element, $"{path}[{index}]");
            index++;
        }

        return values;
    }

    private static long CheckSigned(JsonElement value, string path, long min, long max)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) || number < min || number > max)
        {
            throw Error(path, $"值必须是 {min}–{max} 的整数");
        }

        return number;
    }

    private static ulong CheckUnsigned(JsonElement value, string path, ulong max)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt64(out var number) || number > max)
        {
            throw Error(path, $"值必须是 0–{max} 的无符号整数");
        }

        return number;
    }

    private static float ReadSingle(JsonElement value, string path)
    {
        var number = ReadDouble(value, path);
        var result = (float)number;
        if (!float.IsFinite(result))
        {
            throw Error(path, "值超出 float4 范围");
        }

        return result;
    }

    private static double ReadDouble(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
        {
            throw Error(path, "值必须是有限数字");
        }

        return number;
    }

    private static SecsItem ParseCh2(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw Error(path, "ch2 的值必须是对象");
        }

        ushort? encoding = null;
        string? text = null;
        byte[]? bytes = null;

        foreach (var property in value.EnumerateObject())
        {
            switch (property.Name)
            {
                case "encoding":
                    encoding = (ushort)CheckUnsigned(property.Value, $"{path}.encoding", ushort.MaxValue);
                    break;
                case "text":
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        throw Error($"{path}.text", "text 必须是字符串");
                    }

                    text = property.Value.GetString()!;
                    break;
                case "bytes":
                    bytes = ParseBytes(property.Value, $"{path}.bytes");
                    break;
                default:
                    throw Error(path, $"ch2 不支持字段 '{property.Name}'");
            }
        }

        if ((text is null) == (bytes is null))
        {
            throw Error(path, "ch2 必须且只能包含 text 或 bytes 之一");
        }

        var item = new SecsItem(SecsItemFormat.Ch2, text ?? (object)bytes!);
        if (encoding.HasValue)
        {
            item.EncodingCode = encoding;
        }

        return item;
    }

    private static SecsItem ParseUnknown(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw Error(path, "unknown 的值必须是对象");
        }

        ushort? octal = null;
        byte[]? bytes = null;
        foreach (var property in value.EnumerateObject())
        {
            switch (property.Name)
            {
                case "octal":
                    octal = (ushort)CheckUnsigned(property.Value, $"{path}.octal", ushort.MaxValue);
                    break;
                case "bytes":
                    bytes = ParseBytes(property.Value, $"{path}.bytes");
                    break;
                default:
                    throw Error(path, $"unknown 不支持字段 '{property.Name}'");
            }
        }

        if (octal is null || bytes is null)
        {
            throw Error(path, "unknown 必须同时包含 octal 和 bytes");
        }

        return SecsItem.Unknown(octal.Value, bytes);
    }

    private static void WriteTextOrBytes(Utf8JsonWriter writer, string name, object? value)
    {
        writer.WritePropertyName(name);
        switch (value)
        {
            case string text:
                writer.WriteStringValue(text);
                break;
            case byte[] bytes:
                if (TryDecodeUtf8(bytes, out var decoded))
                {
                    writer.WriteStringValue(decoded);
                }
                else
                {
                    WriteBytes(writer, bytes);
                }

                break;
            default:
                throw new InvalidOperationException($"格式 {name} 的内容类型不受支持：{value?.GetType().Name ?? "null"}。");
        }
    }

    private static void WriteBooleanProperty(Utf8JsonWriter writer, object? value)
    {
        writer.WritePropertyName("bool");
        switch (value)
        {
            case bool scalar:
                writer.WriteBooleanValue(scalar);
                break;
            case bool[] array:
                writer.WriteStartArray();
                foreach (var item in array)
                {
                    writer.WriteBooleanValue(item);
                }

                writer.WriteEndArray();
                break;
            default:
                throw new InvalidOperationException("BOOLEAN 内容类型不受支持。");
        }
    }

    private static void WriteNumberProperty<T>(Utf8JsonWriter writer, string name, object? value)
        where T : struct
    {
        writer.WritePropertyName(name);
        switch (value)
        {
            case T scalar:
                WriteNumber(writer, scalar);
                break;
            case T[] array:
                writer.WriteStartArray();
                foreach (var item in array)
                {
                    WriteNumber(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                throw new InvalidOperationException($"格式 {name} 的内容类型不受支持。");
        }
    }

    private static void WriteNumber(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case sbyte number:
                writer.WriteNumberValue(number);
                break;
            case short number:
                writer.WriteNumberValue(number);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case byte number:
                writer.WriteNumberValue(number);
                break;
            case ushort number:
                writer.WriteNumberValue(number);
                break;
            case uint number:
                writer.WriteNumberValue(number);
                break;
            case ulong number:
                writer.WriteNumberValue(number);
                break;
            case float number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                writer.WriteNumberValue(number);
                break;
            default:
                throw new InvalidOperationException($"不支持的数值类型 {value.GetType().Name}。");
        }
    }

    private static void WriteCh2(Utf8JsonWriter writer, SecsItem item)
    {
        writer.WritePropertyName("ch2");
        writer.WriteStartObject();
        if (item.EncodingCode is { } encoding)
        {
            writer.WriteNumber("encoding", encoding);
        }

        switch (item.Value)
        {
            case string text:
                writer.WriteString("text", text);
                break;
            case byte[] bytes:
                if (item.EncodingCode == 2 && TryDecodeUtf8(bytes, out var decoded))
                {
                    writer.WriteString("text", decoded);
                }
                else
                {
                    writer.WritePropertyName("bytes");
                    WriteBytes(writer, bytes);
                }

                break;
            default:
                throw new InvalidOperationException("CH2 内容类型不受支持。");
        }

        writer.WriteEndObject();
    }

    private static void WriteUnknown(Utf8JsonWriter writer, SecsItem item)
    {
        writer.WritePropertyName("unknown");
        writer.WriteStartObject();
        writer.WriteNumber("octal", item.FormatOctal);
        writer.WritePropertyName("bytes");
        WriteBytes(writer, (byte[])RequireValue<byte[]>(item.Value));
        writer.WriteEndObject();
    }

    private static void WriteBytes(Utf8JsonWriter writer, byte[] bytes)
    {
        writer.WriteStartArray();
        foreach (var value in bytes)
        {
            writer.WriteNumberValue(value);
        }

        writer.WriteEndArray();
    }

    private static bool TryDecodeUtf8(byte[] bytes, out string text)
    {
        try
        {
            text = StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            return false;
        }
    }

    private static T RequireValue<T>(object? value)
        where T : class
        => value as T ?? throw new InvalidOperationException($"item 内容不是 {typeof(T).Name}。");

    private static SecsSimConfigException Error(string path, string message) => new(path, message);
}
