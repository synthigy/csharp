using System.Text.Json;
using System.Text.Json.Nodes;

namespace Synthigy
{
    internal static class Json
    {
        internal static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
        };

        internal static string Serialize(object? value) => JsonSerializer.Serialize(value, Options);

        internal static T? Decode<T>(JsonNode? node)
        {
            if (node == null) return default;
            try
            {
                return node.Deserialize<T>(Options);
            }
            catch (JsonException e)
            {
                throw new SynthigyException("failed to decode result: " + e.Message, "INTERNAL_ERROR");
            }
        }

        internal static JsonNode? Parse(string body, string what)
        {
            try
            {
                return JsonNode.Parse(body);
            }
            catch (JsonException e)
            {
                throw new SynthigyException($"failed to decode {what}: " + e.Message, "INTERNAL_ERROR");
            }
        }
    }
}
