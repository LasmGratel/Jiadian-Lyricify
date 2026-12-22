using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace JiadianLyricify.Core.Ipc;

public sealed class ControlRequest
{
    public string Cmd { get; set; } = string.Empty;
    public int? Value { get; set; }
    public string? Path { get; set; }
}

public sealed class ControlResponse
{
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;
    public JsonElement? Data { get; set; }

    public static ControlResponse Success(string message = "ok", object? data = null)
    {
        JsonElement? elem = data is null
            ? null
            : JsonSerializer.SerializeToElement(data, ControlProtocol.JsonOptions);
        return new ControlResponse { Ok = true, Message = message, Data = elem };
    }

    public static ControlResponse Fail(string message) =>
        new() { Ok = false, Message = message };
}

public static class ControlProtocol
{
    public const string PipeName = "jiadian-lyricify-control";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static bool IsServerAvailable(int timeoutMs = 250)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            client.Connect(timeoutMs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static ControlResponse Send(ControlRequest request, int connectTimeoutMs = 2000, int readTimeoutMs = 10000)
    {
        using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
        client.Connect(connectTimeoutMs);
        client.ReadMode = PipeTransmissionMode.Byte;

        using var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, new UTF8Encoding(false), false, 4096, leaveOpen: true);

        string line = JsonSerializer.Serialize(request, JsonOptions);
        writer.WriteLine(line);

        var readTask = reader.ReadLineAsync();
        if (!readTask.Wait(readTimeoutMs))
        {
            return ControlResponse.Fail($"Timed out waiting for response from hook pipe after {readTimeoutMs}ms.");
        }

        string? respLine = readTask.Result;
        if (string.IsNullOrEmpty(respLine))
        {
            return ControlResponse.Fail("Empty response from hook pipe.");
        }

        return JsonSerializer.Deserialize<ControlResponse>(respLine, JsonOptions)
            ?? ControlResponse.Fail("Failed to parse response JSON.");
    }
}
