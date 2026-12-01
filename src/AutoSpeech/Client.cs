using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>Talks to the daemon over its Unix socket: one JSON object per line out, one back.</summary>
public static class Client
{
    /// <summary>Send one request; null when the daemon cannot be reached.</summary>
    public static JsonObject? Send(JsonObject request, int timeoutMs = 5000)
    {
        try
        {
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            sock.ReceiveTimeout = timeoutMs;
            sock.SendTimeout = timeoutMs;
            sock.Connect(new UnixDomainSocketEndPoint(Paths.Socket));
            sock.Send(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"));
            var buf = new byte[65536];
            var sb = new StringBuilder();
            while (true)
            {
                var n = sock.Receive(buf);
                if (n <= 0) break;
                sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                if (sb.ToString().Contains('\n')) break;
            }
            var line = sb.ToString().Split('\n')[0];
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (Exception e) when (e is SocketException or IOException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public static bool DaemonUp() => Send(new JsonObject { ["action"] = "ping" }, 1000) is not null;

    /// <summary>Send, starting the daemon first if it is not answering (launchd normally keeps it up).</summary>
    public static JsonObject? SendEnsuring(JsonObject request, int timeoutMs = 5000)
    {
        var reply = Send(request, timeoutMs);
        if (reply is not null) return reply;
        EnsureDaemon();
        return Send(request, timeoutMs);
    }

    public static void EnsureDaemon()
    {
        if (DaemonUp()) return;
        if (!Paths.IsPrivateRuntime)
        {
            // launchd owns the live daemon: kick it.
            Run("/bin/launchctl", "kickstart", $"gui/{Uid()}/dev.auto-speech.narrator");
            if (WaitUp(3000)) return;
        }
        var exe = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("daemon");
        Process.Start(psi);
        WaitUp(5000);
    }

    static bool WaitUp(int ms)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            if (DaemonUp()) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    public static string Uid() => Run("/usr/bin/id", "-u").Trim();

    public static string Run(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return o;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "";
        }
    }
}
