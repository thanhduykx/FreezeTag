// Copyright (c) Thanh Duy-Steve Author (@thanhduykx) - original contributions. https://github.com/thanhduykx
// Probe app: mimics a trial app writing its "first run" + "last seen" timestamps.
using Microsoft.Win32;

using var key = Registry.CurrentUser.CreateSubKey(@"Software\FreezeTagTest\Trial");
key.SetValue("FirstRun", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
key.SetValue("LastRunTicks", DateTime.Now.ToFileTime(), RegistryValueKind.QWord);
key.SetValue("RunCount", (key.GetValue("RunCount") is int n ? n : 0) + 1, RegistryValueKind.DWord);
key.SetValue("NotATime", "just a string");
key.SetValue("ClockNow", DateTime.Now.ToString("s")); // comes from GetLocalTime — frozen by the hook when wrapped
Console.WriteLine("probe wrote its state; exit");
