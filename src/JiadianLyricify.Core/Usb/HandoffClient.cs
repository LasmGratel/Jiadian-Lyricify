using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace JiadianLyricify.Core.Usb;

public enum GuiProbeKind
{
    Running,
    NotRunning,
    Unreachable,
}

public readonly record struct GuiProbeResult(GuiProbeKind Kind, JsonDocument? Status, string? Error);

public static class HandoffClient
{
    private const string BaseUrl = "http://127.0.0.1:8765";
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(4),
    };

    private static bool IsOfficialGuiProcessRunning()
    {
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string name = p.ProcessName.ToLowerInvariant();
                    if (name.Contains("usb_send_gif") || (name.Contains("v1pro") && name.Contains("控制工具")))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Ignore inaccessible processes
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            // Best-effort check
        }

        return false;
    }

    private static (bool Ok, bool Refused, JsonDocument? Doc, string? Error) PostRaw(string path, object payload)
    {
        try
        {
            string body = JsonSerializer.Serialize(payload);
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = Client.PostAsync(BaseUrl + path, content).GetAwaiter().GetResult();
            string text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                return (false, false, null, $"HTTP {(int)resp.StatusCode}: {text}");
            }
            var doc = JsonDocument.Parse(text);
            return (true, false, doc, null);
        }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException se &&
            se.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionAborted or SocketError.ConnectionReset)
        {
            return (false, true, null, ex.Message);
        }
        catch (Exception ex) when (ex.InnerException is SocketException se &&
            se.SocketErrorCode is SocketError.ConnectionRefused)
        {
            return (false, true, null, ex.Message);
        }
        catch (Exception ex)
        {
            return (false, false, null, ex.Message);
        }
    }

    public static GuiProbeResult Probe()
    {
        var (ok, refused, doc, err) = PostRaw("/usb/status", new { });
        if (ok)
        {
            return new GuiProbeResult(GuiProbeKind.Running, doc, null);
        }

        if (refused)
        {
            if (IsOfficialGuiProcessRunning())
            {
                return new GuiProbeResult(GuiProbeKind.Unreachable, null, "Official GUI process is running, but 127.0.0.1:8765 did not respond.");
            }
            return new GuiProbeResult(GuiProbeKind.NotRunning, null, null);
        }

        return new GuiProbeResult(GuiProbeKind.Unreachable, null, $"Official GUI API error: {err}");
    }

    public static string? ExtractSerial(JsonElement status)
    {
        static string? Pick(JsonElement el)
        {
            if (el.ValueKind != JsonValueKind.Object) return null;
            foreach (string key in new[] { "serial", "sn", "deviceSerial" })
            {
                if (el.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    string? s = prop.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            return null;
        }

        string? direct = Pick(status);
        if (direct is not null) return direct;

        if (status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("devices", out var devs)
            && devs.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in devs.EnumerateArray())
            {
                string? sn = Pick(item);
                if (sn is not null) return sn;
            }
        }

        return null;
    }

    public static JsonDocument Start(string serial, string clientId, int ttlSeconds = 120)
    {
        var (ok, _, doc, err) = PostRaw("/usb/handoff/start", new { serial, clientId, ttlSeconds });
        if (!ok || doc is null)
        {
            throw new IOException($"/usb/handoff/start failed: {err}");
        }
        return doc;
    }

    public static JsonDocument Keepalive(string leaseId, string serial)
    {
        var (ok, _, doc, err) = PostRaw("/usb/handoff/keepalive", new { leaseId, serial });
        if (!ok || doc is null)
        {
            throw new IOException($"/usb/handoff/keepalive failed: {err}");
        }
        return doc;
    }

    public static void Finish(string leaseId, string serial)
    {
        PostRaw("/usb/handoff/finish", new { leaseId, serial }).Doc?.Dispose();
    }
}
