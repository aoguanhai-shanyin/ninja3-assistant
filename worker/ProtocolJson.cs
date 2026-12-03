using System.Buffers;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using OpenCvSharp;

namespace Ninja3Worker;

// The JSON-line protocol includes anonymous replay results and nested model snapshots.
// Only read their properties: output never needs reflective constructors or a generated generic converter.
internal static class ProtocolJson
{
    private static readonly ConditionalWeakTable<Type, (string Name, PropertyInfo Property)[]> Properties = new();

    public static string Serialize(object value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, value);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static JsonElement ToElement(object value) => JsonElement.Parse(Serialize(value));

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); return;
            case string text: writer.WriteStringValue(text); return;
            case bool flag: writer.WriteBooleanValue(flag); return;
            case char c: writer.WriteStringValue(c.ToString()); return;
            case int number: writer.WriteNumberValue(number); return;
            case long number: writer.WriteNumberValue(number); return;
            case byte number: writer.WriteNumberValue(number); return;
            case sbyte number: writer.WriteNumberValue(number); return;
            case short number: writer.WriteNumberValue(number); return;
            case ushort number: writer.WriteNumberValue(number); return;
            case uint number: writer.WriteNumberValue(number); return;
            case ulong number: writer.WriteNumberValue(number); return;
            case double number: writer.WriteNumberValue(number); return;
            case float number: writer.WriteNumberValue(number); return;
            case decimal number: writer.WriteNumberValue(number); return;
            case byte[] bytes: writer.WriteBase64StringValue(bytes); return;
            case JsonElement element: element.WriteTo(writer); return;
            case Enum item:
                string name = item.ToString();
                if (char.IsAsciiDigit(name[0]) || name[0] == '-')
                    writer.WriteNumberValue(Convert.ToInt64(item));
                else
                    writer.WriteStringValue(string.Join(", ", name.Split(", ").Select(JsonNamingPolicy.CamelCase.ConvertName)));
                return;
            case IDictionary map:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in map)
                {
                    writer.WritePropertyName((string)entry.Key);
                    Write(writer, entry.Value);
                }
                writer.WriteEndObject();
                return;
            case IEnumerable items:
                writer.WriteStartArray();
                foreach (object? item in items) Write(writer, item);
                writer.WriteEndArray();
                return;
        }
        var fields = Properties.GetValue(value.GetType(), GetProperties);
        writer.WriteStartObject();
        foreach (var field in fields)
        {
            writer.WritePropertyName(field.Name);
            Write(writer, field.Property.GetValue(value));
        }
        writer.WriteEndObject();
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Rect))]
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Worker result and snapshot properties are rooted by the worker project. External OpenCV coordinate types are explicitly rooted above.")]
    private static (string, PropertyInfo)[] GetProperties(Type type)
    {
        if (type.Assembly != typeof(ProtocolJson).Assembly && type.Assembly != Assembly.GetEntryAssembly() &&
            type != typeof(Rect) && type != typeof(Point) && type != typeof(Size) &&
            AssemblyLoadContext.GetLoadContext(type.Assembly) is not ActivityLoadContext)
            throw new NotSupportedException($"Unsupported Worker protocol payload type: {type}.");
        return type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.GetMethod is not null && property.GetIndexParameters().Length == 0)
            .Select(property => (JsonNamingPolicy.CamelCase.ConvertName(property.Name), property)).ToArray();
    }
}
