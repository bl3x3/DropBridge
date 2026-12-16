// Q60: offline checks for data\settings.ini and the device-name validation.
//
// Compiled by "tools\Build-Supervisor.ps1 -Test" together with Program.cs, so it
// exercises the same Settings class the tray uses. Nothing touches the real
// package: every case runs in a throw-away directory.
using System;
using System.IO;

internal static class SettingsTest
{
    [STAThread]
    public static int Main()
    {
        int failures = 0;
        string root = Path.Combine(Path.GetTempPath(), "dropbridge-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Settings fresh = Settings.Load(root);
            Check(ref failures, fresh.DeviceName == "DropBridge", "default device name");
            Check(ref failures, fresh.Beacon, "beacon defaults to on");
            Check(ref failures, !File.Exists(Path.Combine(root, "settings.ini")),
                "loading alone does not create a file");

            File.WriteAllText(Path.Combine(root, "beacon-off"), "legacy marker");
            Settings migrated = Settings.Load(root);
            Check(ref failures, !migrated.Beacon, "legacy beacon-off marker turns the beacon off");
            File.Delete(Path.Combine(root, "beacon-off"));

            fresh.SetDeviceName("客厅的电脑");
            fresh.SetBeacon(false);
            Settings again = Settings.Load(root);
            Check(ref failures, again.DeviceName == "客厅的电脑", "device name persists");
            Check(ref failures, !again.Beacon, "beacon=off persists");

            // Q64: the still-copy switch defaults to on and is remembered.
            Check(ref failures, again.StillCopy, "stillCopy defaults to on");
            again.SetStillCopy(false);
            Check(ref failures, !Settings.Load(root).StillCopy, "stillCopy=off persists");

            // Q65: the received folder round-trips and bad paths are rejected.
            string custom = Path.Combine(root, "photos");
            again.SetReceivedFolder(custom);
            Check(ref failures, Settings.Load(root).ReceivedFolder == custom, "receivedFolder persists");
            Check(ref failures, Settings.CleanFolder("") == "", "empty folder means default");
            Check(ref failures, Settings.CleanFolder(null) == null, "null folder rejected");
            Check(ref failures, Settings.CleanFolder("   ") == "", "blank folder means default");

            Directory.CreateDirectory(custom);
            string probe = Path.Combine(custom, ".dropbridge-write-test");
            File.WriteAllText(probe, "keep");
            var supervisor = new Supervisor(root, "offline", false);
            string error;
            Check(ref failures, supervisor.SetReceivedFolder(custom, out error), "writable folder: " + error);
            Check(ref failures, File.Exists(probe) && File.ReadAllText(probe) == "keep" &&
                Directory.GetFiles(custom).Length == 1, "probe preserves existing files and leaves no temp");

            var activity = (ReceiveActivity)typeof(Supervisor).GetField("_activity",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(supervisor);
            string oldName = supervisor.ActiveName;
            string nextFolder = Path.Combine(root, "next");
            activity.Read("{\"event\":\"waiting\",\"count\":1}", DateTime.UtcNow);
            Check(ref failures, !supervisor.RenameReceiver("新名称", out error) && error == null &&
                supervisor.ActiveName == oldName && supervisor.SettingsPending, "defer name while approved");
            activity.Read("{\"event\":\"uploads\",\"active\":2}", DateTime.UtcNow);
            activity.Read("{\"event\":\"waiting\",\"count\":0}", DateTime.UtcNow);
            Check(ref failures, supervisor.SetReceivedFolder(nextFolder, out error) && error == null &&
                supervisor.ReceivedDirectory == custom, "retain old folder during transfer");
            activity.Read("{\"event\":\"uploads\",\"active\":1}", DateTime.UtcNow);
            Check(ref failures, !supervisor.ApplyReceiverSettings(out error) && supervisor.SettingsPending,
                "first completion must not activate new settings");
            activity.Read("{\"event\":\"uploads\",\"active\":0}", DateTime.UtcNow);
            Check(ref failures, supervisor.ApplyReceiverSettings(out error) && !supervisor.SettingsPending &&
                supervisor.ActiveName == "新名称" && supervisor.ReceivedDirectory == nextFolder,
                "apply settings together after last completion");

            string picture = Path.Combine(custom, "照片.夏天.png");
            using (var image = new System.Drawing.Bitmap(4, 4))
                image.Save(picture, System.Drawing.Imaging.ImageFormat.Png);
            string first = Path.Combine(custom, "照片.夏天-still.jpg");
            string second = Path.Combine(custom, "照片.夏天-still-1.jpg");
            File.WriteAllText(first, "first");
            File.WriteAllText(second, "second");
            string saved;
            Check(ref failures, StillCopy.TryCreate(picture, out saved, out error), "JPEG: " + error);
            Check(ref failures, saved == Path.Combine(custom, "照片.夏天-still-2.jpg") &&
                File.Exists(saved) && new FileInfo(saved).Length > 0, "first unused JPEG number");
            File.WriteAllText(picture, "bad image");
            Check(ref failures, !StillCopy.TryCreate(picture, out saved, out error), "decode failure");
            Check(ref failures, File.ReadAllText(first) == "first" && File.ReadAllText(second) == "second"
                && Directory.GetFiles(custom).Length == 5, "no overwritten JPEG or abandoned temp");

            // Q51 workaround: refresh after a transfer defaults to on and is remembered,
            // without disturbing the other keys in the same file.
            Check(ref failures, Settings.Load(root).RefreshAfterTransfer, "refreshAfterTransfer defaults to on");
            again.SetRefreshAfterTransfer(false);
            Settings refreshed = Settings.Load(root);
            Check(ref failures, !refreshed.RefreshAfterTransfer, "refreshAfterTransfer=off persists");
            Check(ref failures, refreshed.ReceivedFolder == custom && !refreshed.StillCopy,
                "other settings survive the refresh switch");

            Check(ref failures, Settings.CleanName("DropBridge") == "DropBridge", "plain name accepted");
            Check(ref failures, Settings.CleanName("  小林 的电脑  ") == "小林 的电脑", "trimmed");
            Check(ref failures, Settings.CleanName("") == null, "empty rejected");
            Check(ref failures, Settings.CleanName("   ") == null, "blank rejected");
            Check(ref failures, Settings.CleanName(new string('a', 64)) == null, "64 chars rejected");
            Check(ref failures, Settings.CleanName(new string('a', 63)) != null, "63 chars accepted");
            Check(ref failures, Settings.CleanName("a/b") == null, "slash rejected");
            Check(ref failures, Settings.CleanName("a\\b") == null, "backslash rejected");
            Check(ref failures, Settings.CleanName("a:b") == null, "colon rejected");
            Check(ref failures, Settings.CleanName("a\tb") == null, "control char rejected");
            Check(ref failures, Settings.CleanName("a\u202Eb") == null, "bidi override rejected");
            Check(ref failures, Settings.CleanName("d\u00e9j\u00e0-vu") == "d\u00e9j\u00e0-vu", "accents accepted");

            // A hand-edited file with an unusable name must not poison the tray.
            File.WriteAllText(Path.Combine(root, "settings.ini"), "deviceName=a/b\nbeacon=false\n");
            Settings edited = Settings.Load(root);
            Check(ref failures, edited.DeviceName == "DropBridge", "invalid name in the file falls back");
            Check(ref failures, !edited.Beacon, "the rest of the file is still read");
        }
        finally
        {
            try { Directory.Delete(root, true); }
            catch (Exception) { }
        }

        Console.WriteLine(failures == 0 ? "PASS settings" : "FAIL settings (" + failures + " case(s))");
        return failures == 0 ? 0 : 1;
    }

    private static void Check(ref int failures, bool ok, string what)
    {
        if (ok) return;
        failures++;
        Console.WriteLine("FAIL " + what);
    }
}
