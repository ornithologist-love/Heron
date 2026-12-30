using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

// A history preview needs neither model content nor a UTF-16 copy of the image.
// Keep the existing JSON wire format, including escaped '+' in older uploads.
internal sealed record StoredAttachment(string Name, string MediaType, int? Width, int? Height,
    [property: JsonRequired, JsonConverter(typeof(StoredAttachment.EncodedReader))] ReadOnlyMemory<byte> Base64)
{
    internal int Bytes { get; private set; }

    internal static StoredAttachment[] Read(string path)
    {
        var files = TurnStore.Read<StoredAttachment[]>(path) ?? throw new InvalidDataException("Missing attachment.");
        Upload.CheckLimits(files.Length, files.Sum(f => (long)f.Base64.Length));
        foreach (var file in files)
        {
            if (!System.Buffers.Text.Base64.IsValid(file.Base64.Span, out var size)) throw new FormatException();
            if (!Upload.ValidateType(file.Name, file.MediaType, size))
                new UTF8Encoding(false, true).GetCharCount(Convert.FromBase64String(Encoding.ASCII.GetString(file.Base64.Span)));
            file.Bytes = size;
        }
        return files;
    }

    private sealed class EncodedReader : JsonConverter<ReadOnlyMemory<byte>>
    {
        public override ReadOnlyMemory<byte> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String) throw new JsonException();
            var bytes = GC.AllocateUninitializedArray<byte>(reader.ValueSpan.Length);
            return bytes.AsMemory(0, reader.CopyString(bytes));
        }

        public override void Write(Utf8JsonWriter writer, ReadOnlyMemory<byte> value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Span);
    }

    internal IResult ImageResult() => new ImageResponse(this);

    private sealed class ImageResponse(StoredAttachment file) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            var output = context.Response.BodyWriter;
            using var json = new Utf8JsonWriter(output);
            json.WriteStartObject();
            json.WriteString("mediaType", file.MediaType);
            json.WritePropertyName("data");
            var remaining = file.Base64;
            do
            {
                int count = Math.Min(remaining.Length, 16 * 1024);
                json.WriteStringValueSegment(remaining.Span[..count], count == remaining.Length);
                remaining = remaining[count..];
                if (remaining.IsEmpty) json.WriteEndObject();
                json.Flush();
                var result = await output.FlushAsync(context.RequestAborted);
                if (result.IsCompleted || result.IsCanceled) return;
            } while (!remaining.IsEmpty);
        }
    }
}
