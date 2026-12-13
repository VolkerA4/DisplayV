using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.ApplicationModel.AppService;
using Windows.Foundation.Collections;

namespace DisplayVHelper
{
    // Full-trust companion process: the UWP widget can't call the display configuration APIs or write
    // the Auto HDR preference itself, so it sends requests here over an AppService and this process
    // does the real work.
    internal static class Program
    {
        private const string ServiceName = "DisplayVService";
        private const int ConnectAttempts = 5;
        private static readonly ManualResetEvent Done = new ManualResetEvent(false);
        private static AppServiceConnection live; // keeps the open connection referenced for the helper's lifetime

        [MTAThread]
        private static void Main(string[] args)
        {
            // DisplayVHelper.exe --dump prints what a snapshot sees, for debugging outside the widget.
            if (args.Length > 0 && args[0] == "--dump")
            {
                Dump();
                return;
            }

            StopOtherInstances();
            Task.Run(ConnectAsync);
            Done.WaitOne();
        }

        // There should only ever be one helper. A relaunch means the widget decided the old one was dead or
        // hung, so make sure it really is gone before this one takes over.
        private static void StopOtherInstances()
        {
            int self = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("DisplayVHelper"))
            {
                try
                {
                    if (p.Id != self)
                    {
                        p.Kill();
                        p.WaitForExit(2000);
                    }
                }
                catch
                {
                    // Already exited, or not ours to stop.
                }
                finally
                {
                    p.Dispose();
                }
            }
        }

        private static async Task ConnectAsync()
        {
            try
            {
                for (int attempt = 1; attempt <= ConnectAttempts; attempt++)
                {
                    var connection = new AppServiceConnection
                    {
                        AppServiceName = ServiceName,
                        PackageFamilyName = Package.Current.Id.FamilyName
                    };
                    connection.RequestReceived += OnRequestReceived;
                    // Widget went away (or closed the connection): nothing left to serve.
                    connection.ServiceClosed += (s, e) => Done.Set();

                    var status = await connection.OpenAsync();
                    if (status == AppServiceConnectionStatus.Success)
                    {
                        live = connection;
                        return;
                    }

                    // The widget may still be starting up: wait a moment and try again.
                    connection.Dispose();
                    await Task.Delay(500);
                }
            }
            catch
            {
                // Fall through and exit; the widget will start a new helper when it next needs one.
            }
            Done.Set();
        }

        private static async void OnRequestReceived(AppServiceConnection sender, AppServiceRequestReceivedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                ValueSet response;
                try
                {
                    response = Handle(args.Request.Message);
                }
                catch (Exception ex)
                {
                    // A bad request must never take the whole helper down.
                    response = new ValueSet { ["ok"] = false, ["error"] = ex.GetType().Name + ": " + ex.Message };
                }
                await args.Request.SendResponseAsync(response);
            }
            catch
            {
                // The widget closed the connection mid-request; nothing to reply to.
            }
            finally
            {
                deferral.Complete();
            }
        }

        private static ValueSet Handle(ValueSet request)
        {
            var response = new ValueSet();
            string op = request["op"] as string;
            string key = request.ContainsKey("key") ? request["key"] as string : null;
            object value = request.ContainsKey("value") ? request["value"] : null;

            if (op == "snapshot")
            {
                return HandleSnapshot(key, value != null && Convert.ToBoolean(value), response);
            }

            bool ok;
            string error = null;
            DisplayInfo display;
            switch (op)
            {
                case "setHdr":
                    ok = SetHdr(Convert.ToBoolean(value), mainOnly: key == "main", out error);
                    break;
                case "setAutoHdr":
                    ok = AutoHdr.TrySet(Convert.ToBoolean(value), out error);
                    break;
                case "setSdr":
                    display = Displays.Find(key, out error);
                    ok = display != null && Displays.TrySetSdr(display, Convert.ToInt32(value), out error);
                    break;
                case "setScale":
                    display = Displays.Find(key, out error);
                    ok = display != null && Displays.TrySetScale(display, Convert.ToInt32(value), out error);
                    break;
                case "setMode":
                    var mode = (int[])value;
                    display = Displays.Find(key, out error);
                    ok = display != null && Displays.TrySetMode(display, mode[0], mode[1], mode[2], out error);
                    break;
                case "setProjection":
                    ok = Displays.TrySetProjection(Convert.ToUInt32(value), out error);
                    break;
                default:
                    ok = false;
                    error = "Unknown request: " + op;
                    break;
            }

            response["ok"] = ok;
            if (!ok) response["error"] = error ?? "Display error";
            return response;
        }

        // Main only: HDR follows the switch on the main display and is off everywhere else.
        // All displays: every display that supports HDR follows the switch.
        private static bool SetHdr(bool on, bool mainOnly, out string error)
        {
            error = null;
            if (!Displays.TryList(out var displays, out error)) return false;
            var main = displays.FirstOrDefault(d => d.IsPrimary) ?? displays.FirstOrDefault();

            bool ok = true;
            foreach (var d in displays.Where(d => d.HdrSupported))
            {
                bool want = mainOnly ? on && ReferenceEquals(d, main) : on;
                if (d.HdrOn == want) continue;
                if (!Displays.TrySetHdr(d, want, out string e))
                {
                    ok = false;
                    error = e;
                }
            }
            if (on && main != null && !main.HdrSupported && mainOnly)
            {
                ok = false;
                error = "The main display doesn't support HDR";
            }
            return ok;
        }

        // ---- Snapshot: everything one poll needs, in a single round trip ----
        // Fields are prefixed per part ("disp.", "auto.", "proj.", "modes.") and each part carries its
        // own ok/error, so one failing part doesn't hide the others. Modes are for the display 'id' (the
        // main display when it isn't found) and only when asked for, since listing them is the slow part.

        private static ValueSet HandleSnapshot(string id, bool includeModes, ValueSet response)
        {
            bool listed = Displays.TryList(out var displays, out string error);
            WritePart(response, "disp.", listed, error);
            if (listed)
            {
                response["disp.ids"] = displays.Select(d => d.Id).ToArray();
                response["disp.names"] = displays.Select(d => d.Name).ToArray();
                response["disp.primary"] = displays.Select(d => d.IsPrimary).ToArray();
                response["disp.hdrSupported"] = displays.Select(d => d.HdrSupported).ToArray();
                response["disp.hdrOn"] = displays.Select(d => d.HdrOn).ToArray();
                response["disp.sdr"] = displays.Select(d => d.SdrPercent).ToArray();
                response["disp.scale"] = displays.Select(d => d.ScalePercent).ToArray();
                response["disp.scaleRec"] = displays.Select(d => d.ScaleRecommended).ToArray();
                // One comma-separated list of offered percentages per display.
                response["disp.scaleOptions"] = displays.Select(d => string.Join(",", d.ScaleOptions)).ToArray();
            }

            bool autoOk = AutoHdr.TryGet(out bool autoOn, out error);
            WritePart(response, "auto.", autoOk, error);
            if (autoOk) response["auto.on"] = autoOn;

            bool projOk = Displays.TryGetProjection(out uint topology, out int connected, out error);
            WritePart(response, "proj.", projOk, error);
            if (projOk)
            {
                response["proj.topology"] = (int)topology;
                response["proj.connected"] = connected;
            }

            if (includeModes)
            {
                var display = listed ? displays.Find(d => d.Id == id) ?? displays.FirstOrDefault() : null;
                List<DisplayMode> modes = null;
                DisplayMode current = default;
                bool modesOk = display != null && Displays.TryGetModes(display, out modes, out current, out error);
                WritePart(response, "modes.", modesOk, display == null ? "No display" : error);
                if (modesOk)
                {
                    response["modes.id"] = display.Id;
                    response["modes.widths"] = modes.Select(m => m.Width).ToArray();
                    response["modes.heights"] = modes.Select(m => m.Height).ToArray();
                    response["modes.freqs"] = modes.Select(m => m.Frequency).ToArray();
                    response["modes.current"] = new[] { current.Width, current.Height, current.Frequency };
                }
            }

            response["ok"] = true;
            return response;
        }

        private static void WritePart(ValueSet response, string prefix, bool ok, string error)
        {
            response[prefix + "ok"] = ok;
            if (!ok) response[prefix + "error"] = error ?? "Display error";
        }

        private static void Dump()
        {
            var watch = Stopwatch.StartNew();
            var snapshot = HandleSnapshot(null, true, new ValueSet());
            long ms = watch.ElapsedMilliseconds;
            foreach (var kv in snapshot.OrderBy(kv => kv.Key))
            {
                string text = kv.Value is Array a
                    ? "[" + string.Join(", ", a.Cast<object>()) + "]"
                    : Convert.ToString(kv.Value);
                Console.WriteLine(kv.Key + " = " + text);
            }
            Console.WriteLine("snapshot took " + ms + " ms");
        }
    }
}
