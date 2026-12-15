using System.Text.Json;

namespace Jibo.Cloud.Api.Hosting;

internal static class SocketMessageTypeReader
{
    internal static string Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "BINARY_OR_EMPTY";

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                ? type.GetString() ?? "UNKNOWN"
                : "UNKNOWN";
        }
        catch
        {
            return "TEXT";
        }
    }

    internal static string ReadTransId(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.TryGetProperty("transID", out var transId) &&
                   transId.ValueKind == JsonValueKind.String
                ? transId.GetString() ?? string.Empty
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
