using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace DisplayVHelper
{
    // Auto HDR has no API: Settings stores it in the per-user DirectX preferences string
    // ("AutoHDREnable=1;VRROptimizeEnable=1;..."), and games read it when they start.
    internal static class AutoHdr
    {
        private const string KeyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
        private const string ValueName = "DirectXUserGlobalSettings";
        private const string Setting = "AutoHDREnable";
        private const string SwapEffectSetting = "SwapEffectUpgradeEnable";

        public static bool TryGet(out bool enabled, out string error)
        {
            enabled = false;
            error = null;
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    // Some builds store a larger number here; bit 0 is the switch.
                    enabled = (ReadFlag(Parse(key?.GetValue(ValueName) as string)) & 1) != 0;
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool TrySet(bool enabled, out string error)
        {
            error = null;
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    var settings = Parse(key.GetValue(ValueName) as string);
                    int flag = ReadFlag(settings);
                    flag = enabled ? flag | 1 : flag & ~1;

                    // Keep the other settings and their order exactly as they were. Auto HDR also needs
                    // "Optimizations for windowed games", which Game Bar turns on alongside it.
                    Put(settings, Setting, flag.ToString());
                    if (enabled) Put(settings, SwapEffectSetting, "1");

                    key.SetValue(ValueName, string.Concat(settings.Select(kv => kv.Key + "=" + kv.Value + ";")), RegistryValueKind.String);
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = "Couldn't change Auto HDR: " + ex.Message;
                return false;
            }
        }

        private static void Put(List<KeyValuePair<string, string>> settings, string name, string value)
        {
            var item = new KeyValuePair<string, string>(name, value);
            int i = settings.FindIndex(kv => kv.Key == name);
            if (i >= 0) settings[i] = item; else settings.Add(item);
        }

        private static int ReadFlag(List<KeyValuePair<string, string>> settings)
        {
            var value = settings.FirstOrDefault(kv => kv.Key == Setting).Value;
            return int.TryParse(value, out int n) ? n : 0;
        }

        private static List<KeyValuePair<string, string>> Parse(string text) =>
            (text ?? string.Empty)
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Split(new[] { '=' }, 2))
                .Where(kv => kv.Length == 2)
                .Select(kv => new KeyValuePair<string, string>(kv[0], kv[1]))
                .ToList();
    }
}
