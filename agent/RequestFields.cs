using System.Text.Json;

namespace Shellbridge;

/// <summary>Reading the relay's requests, whose number fields are all optional.</summary>
static class RequestFields
{
    /// <summary>A whole number; null when the field is missing or is not a number that fits an int.</summary>
    public static int? Int(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
