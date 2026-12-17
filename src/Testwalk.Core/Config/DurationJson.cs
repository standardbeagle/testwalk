using System.Text.Json;
using System.Text.Json.Serialization;

namespace Testwalk.Config;

/// <summary>A <see cref="Duration"/> on the wire is the text a workflow writes (<c>"10m"</c>); anything else is refused.</summary>
public sealed class DurationJsonConverter : JsonConverter<Duration>
{
    public override Duration Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && Duration.TryParse(reader.GetString()!, out var duration)
            ? duration
            : throw new JsonException("a duration such as \"90s\", \"10m\" or \"1h\" is required");

    public override void Write(Utf8JsonWriter writer, Duration value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}

/// <summary>A <see cref="Backoff"/> on the wire is the text a workflow writes (<c>"1m..15m"</c>); anything else is refused.</summary>
public sealed class BackoffJsonConverter : JsonConverter<Backoff>
{
    public override Backoff Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && Backoff.TryParse(reader.GetString()!, out var backoff)
            ? backoff
            : throw new JsonException("a back-off such as \"1m..15m\" is required");

    public override void Write(Utf8JsonWriter writer, Backoff value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}
