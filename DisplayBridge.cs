using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.ApplicationModel.AppService;
using Windows.ApplicationModel.Background;
using Windows.Foundation.Collections;

namespace DisplayV
{
    internal sealed class DisplayInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool IsPrimary { get; set; }
        public bool HdrSupported { get; set; }
        public bool HdrOn { get; set; }
        public int SdrPercent { get; set; } // -1 when unknown
        public int ScalePercent { get; set; } // -1 when unknown
        public int ScaleRecommended { get; set; }
        public int[] ScaleOptions { get; set; }
        public override string ToString() => Name;
    }

    internal struct DisplayMode
    {
        public int Width;
        public int Height;
        public int Frequency;
    }

    // Everything one poll needs, fetched in a single round trip. Each part has its own error (null when ok).
    internal sealed class DisplaySnapshot
    {
        public List<DisplayInfo> Displays = new List<DisplayInfo>();
        public string DisplaysError;

        public bool AutoHdr;
        public string AutoHdrError;

        public int Topology;  // 1 PC screen only, 2 Duplicate, 4 Extend, 8 Second screen only, 0 unknown
        public int Connected; // connected displays, active or not
        public string ProjectionError;

        // Only filled when modes were requested.
        public string ModesId;
        public List<DisplayMode> Modes;
        public DisplayMode CurrentMode;
        public string ModesError;
    }

    // Widget side of the DisplayVHelper link: hosts the AppService the helper connects to, launches the
    // helper on demand, and turns requests into results.
    //
    // It heals itself. If the helper dies or hangs, or Windows drops the connection (for example while the
    // app was suspended), a failed request throws the dead connection away, starts a fresh helper and
    // retries once, so the widget recovers without the user doing anything.
    internal static class DisplayBridge
    {
        private const int RequestTimeoutMs = 4000;  // a helper that doesn't answer in this time is treated as hung
        private const int ChangeTimeoutMs = 15000;  // changes can take seconds: the screen re-syncs on a mode or HDR switch
        private const int ConnectTimeoutMs = 6000;  // how long to wait for a newly launched helper to connect
        private static readonly TimeSpan MinLaunchInterval = TimeSpan.FromSeconds(1); // never hammer launches

        private static readonly object StateLock = new object();
        private static readonly SemaphoreSlim connectLock = new SemaphoreSlim(1, 1);
        private static AppServiceConnection connection;
        private static BackgroundTaskDeferral connectionDeferral;
        private static TaskCompletionSource<bool> ready = new TaskCompletionSource<bool>();
        private static DateTime lastLaunchUtc = DateTime.MinValue;

        // True when a request failed even after restarting the helper. Interacting with the widget then
        // forces a fresh helper (see RecoverAsync).
        public static bool IsFaulted { get; private set; }

        public static void OnAppServiceActivated(AppServiceTriggerDetails details, BackgroundTaskDeferral deferral)
        {
            var conn = details.AppServiceConnection;
            conn.ServiceClosed += (s, e) => OnConnectionClosed(conn);

            AppServiceConnection oldConn;
            BackgroundTaskDeferral oldDeferral;
            lock (StateLock)
            {
                oldConn = connection;
                oldDeferral = connectionDeferral;
                connection = conn;
                connectionDeferral = deferral;
            }
            Discard(oldConn, oldDeferral); // a newer helper replaces any older one
            ready.TrySetResult(true);
        }

        // Called when a connection closes, and when Windows cancels the background task that hosts it.
        public static void OnConnectionClosed(AppServiceConnection conn)
        {
            BackgroundTaskDeferral deferral;
            lock (StateLock)
            {
                if (!ReferenceEquals(connection, conn)) return; // an older connection closing: nothing to do
                deferral = connectionDeferral;
                connection = null;
                connectionDeferral = null;
                ready = new TaskCompletionSource<bool>();
            }
            Discard(null, deferral);
        }

        private static void Discard(AppServiceConnection conn, BackgroundTaskDeferral deferral)
        {
            try { conn?.Dispose(); } catch { }
            try { deferral?.Complete(); } catch { }
        }

        // Returns a live connection, launching the helper if there isn't one. 'failed' is the connection a
        // request just failed on: it is thrown away unless another caller has already replaced it.
        private static async Task<AppServiceConnection> EnsureConnectedAsync(AppServiceConnection failed = null)
        {
            var current = connection;
            if (current != null && failed == null) return current;

            await connectLock.WaitAsync();
            try
            {
                AppServiceConnection stale = null;
                BackgroundTaskDeferral staleDeferral = null;
                lock (StateLock)
                {
                    if (failed != null && ReferenceEquals(connection, failed))
                    {
                        stale = connection;
                        staleDeferral = connectionDeferral;
                        connection = null;
                        connectionDeferral = null;
                        ready = new TaskCompletionSource<bool>();
                    }
                }
                Discard(stale, staleDeferral);

                if (connection != null) return connection; // someone else already restarted it

                var wait = lastLaunchUtc + MinLaunchInterval - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                lastLaunchUtc = DateTime.UtcNow;

                var readyTask = ready.Task;
                try
                {
                    // The helper replaces any stale copy of itself when it starts.
                    await FullTrustProcessLauncher.LaunchFullTrustProcessForCurrentAppAsync();
                }
                catch
                {
                    return null;
                }

                await Task.WhenAny(readyTask, Task.Delay(ConnectTimeoutMs));
                return connection;
            }
            finally
            {
                connectLock.Release();
            }
        }

        // Throws away the current helper connection and starts a fresh helper. Used when the user interacts
        // with a widget that is in a failed state.
        public static async Task RecoverAsync()
        {
            var conn = await EnsureConnectedAsync(failed: connection);
            IsFaulted = conn == null;
        }

        // ---- Requests. Each returns null on success, or an error message. ----

        // mainOnly: HDR on the main display only (others off). Otherwise on every display that supports it.
        public static Task<string> SetHdrAsync(bool on, bool mainOnly) => SendAsync("setHdr", on, mainOnly ? "main" : "all");
        public static Task<string> SetAutoHdrAsync(bool on) => SendAsync("setAutoHdr", on);
        public static Task<string> SetSdrAsync(string displayId, int percent) => SendAsync("setSdr", percent, displayId);
        public static Task<string> SetScaleAsync(string displayId, int percent) => SendAsync("setScale", percent, displayId);
        public static Task<string> SetModeAsync(string displayId, DisplayMode mode) =>
            SendAsync("setMode", new[] { mode.Width, mode.Height, mode.Frequency }, displayId);
        public static Task<string> SetProjectionAsync(int topology) => SendAsync("setProjection", topology);

        private static async Task<string> SendAsync(string op, object value, string key = null) =>
            (await SendRawAsync(op, value, key, ChangeTimeoutMs)).Error;

        // The display list, Auto HDR and projection, plus the mode list of 'modesFor' when includeModes.
        public static async Task<DisplaySnapshot> GetSnapshotAsync(string modesFor, bool includeModes)
        {
            var reply = await SendRawAsync("snapshot", includeModes, modesFor, RequestTimeoutMs);
            var snapshot = new DisplaySnapshot();
            if (reply.Error != null)
            {
                snapshot.DisplaysError = snapshot.AutoHdrError = snapshot.ProjectionError = reply.Error;
                if (includeModes) snapshot.ModesError = reply.Error;
                return snapshot;
            }

            var msg = reply.Message;
            if ((snapshot.DisplaysError = PartError(msg, "disp.")) == null)
            {
                var ids = (string[])msg["disp.ids"];
                var names = (string[])msg["disp.names"];
                var primary = (bool[])msg["disp.primary"];
                var hdrSupported = (bool[])msg["disp.hdrSupported"];
                var hdrOn = (bool[])msg["disp.hdrOn"];
                var sdr = (int[])msg["disp.sdr"];
                var scale = (int[])msg["disp.scale"];
                var scaleRec = (int[])msg["disp.scaleRec"];
                var scaleOptions = (string[])msg["disp.scaleOptions"];
                for (int i = 0; i < ids.Length; i++)
                {
                    snapshot.Displays.Add(new DisplayInfo
                    {
                        Id = ids[i], Name = names[i], IsPrimary = primary[i],
                        HdrSupported = hdrSupported[i], HdrOn = hdrOn[i], SdrPercent = sdr[i],
                        ScalePercent = scale[i], ScaleRecommended = scaleRec[i],
                        ScaleOptions = scaleOptions[i].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray()
                    });
                }
            }

            if ((snapshot.AutoHdrError = PartError(msg, "auto.")) == null)
            {
                snapshot.AutoHdr = (bool)msg["auto.on"];
            }

            if ((snapshot.ProjectionError = PartError(msg, "proj.")) == null)
            {
                snapshot.Topology = (int)msg["proj.topology"];
                snapshot.Connected = (int)msg["proj.connected"];
            }

            if (includeModes && (snapshot.ModesError = PartError(msg, "modes.")) == null)
            {
                snapshot.ModesId = (string)msg["modes.id"];
                var widths = (int[])msg["modes.widths"];
                var heights = (int[])msg["modes.heights"];
                var freqs = (int[])msg["modes.freqs"];
                snapshot.Modes = new List<DisplayMode>();
                for (int i = 0; i < widths.Length; i++)
                {
                    snapshot.Modes.Add(new DisplayMode { Width = widths[i], Height = heights[i], Frequency = freqs[i] });
                }
                var current = (int[])msg["modes.current"];
                snapshot.CurrentMode = new DisplayMode { Width = current[0], Height = current[1], Frequency = current[2] };
            }
            return snapshot;
        }

        // A snapshot part reports its own ok/error; null means the part is ok.
        private static string PartError(ValueSet msg, string prefix)
        {
            if (msg.TryGetValue(prefix + "ok", out object ok) && (bool)ok) return null;
            return msg.TryGetValue(prefix + "error", out object err) ? err as string ?? "Display error" : "Display error";
        }

        private struct Reply
        {
            public ValueSet Message;
            public string Error; // null when the helper reported ok
        }

        private static async Task<Reply> SendRawAsync(string op, object value, string key, int timeoutMs)
        {
            string lastError = "Starting display helper...";
            AppServiceConnection failed = null;

            // Two tries: if the first fails the connection is dead or the helper is hung, so restart it and retry.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var conn = await EnsureConnectedAsync(failed);
                if (conn == null)
                {
                    lastError = "Starting display helper...";
                    failed = null;
                    continue;
                }

                var request = new ValueSet { ["op"] = op };
                if (value != null) request["value"] = value;
                if (key != null) request["key"] = key;

                try
                {
                    var send = conn.SendMessageAsync(request).AsTask();
                    send.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

                    if (await Task.WhenAny(send, Task.Delay(timeoutMs)) != send)
                    {
                        lastError = "Display helper isn't responding";
                        failed = conn;
                        continue;
                    }

                    var result = await send;
                    if (result.Status != AppServiceResponseStatus.Success)
                    {
                        lastError = "Helper: " + result.Status;
                        failed = conn;
                        continue;
                    }

                    IsFaulted = false;
                    var msg = result.Message;
                    if (msg.TryGetValue("ok", out object ok) && (bool)ok)
                    {
                        return new Reply { Message = msg };
                    }
                    return new Reply { Error = msg.TryGetValue("error", out object err) ? err as string : "Display error" };
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    failed = conn;
                }
            }

            IsFaulted = true;
            return new Reply { Error = lastError };
        }
    }
}
