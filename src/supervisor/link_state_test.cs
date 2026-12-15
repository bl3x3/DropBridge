// Offline check of what the tray reads from the backends' log lines, and of the
// clock that leaves out the time this process was suspended.
using System;
using System.Threading;

internal static class LinkStateTest
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static int Main()
    {
        // Stored files: only a plain name right after the time stamp counts.
        const string stamp = "2026-12-15 22:00:00,123 INFO ";
        Require(Supervisor.StoredName(stamp + "@stored IMG_0001.HEIC") == "IMG_0001.HEIC", "plain name");
        Require(Supervisor.StoredName(stamp + "@stored %E7%85%A7%E7%89%87%201.jpg") == "照片 1.jpg", "encoded name");
        Require(Supervisor.StoredName(stamp + "@stored ..%5C..%5Cx.exe") == null, "a path was accepted");
        Require(Supervisor.StoredName(stamp + "@stored C%3Ax") == null, "a stream was accepted");
        Require(Supervisor.StoredName(stamp + "ask from a phone: a INFO @stored x.jpg") == null,
                "a name inside another line was accepted");
        Require(Supervisor.StoredName(stamp + "receiving as PC") == null, "another line was accepted");
        Console.WriteLine("PASS: stored-file lines");

        // Peers and followers, from awdld's status line.
        var supervisor = new Supervisor(".", "offline", false);
        supervisor.OnPeerStatus("22:19:20 INFO : peers 2 | rx action 10, data 4 | tx action 9, data 3 | followers 1 | sync tree x");
        Require(supervisor.Peers == 2 && supervisor.Followers == 1, "counts not read");
        Require(supervisor.IgnoredSeconds == 0, "followed, yet counted as ignored");
        Require(!supervisor.NobodyUsesTheLink, "a follower would lose the address it uses");
        supervisor.OnPeerStatus("peers 1 | rx action 10 | followers 0 | sync tree x");
        Thread.Sleep(700);
        double ignored = supervisor.IgnoredSeconds;
        Require(ignored > 0.3 && ignored < 5, "ignored time wrong: " + ignored);
        supervisor.OnPeerStatus("peers 1 | rx action 10 | followers 0 | sync tree x");
        Require(supervisor.IgnoredSeconds >= ignored, "a repeated line restarted the count");
        supervisor.OnPeerStatus("peers changed master, now:");
        Require(supervisor.Peers == 1, "another line changed the counts");
        supervisor.OnPeerStatus("peers 0 | rx action 10 | followers 0 | sync tree x");
        Require(supervisor.IgnoredSeconds == 0, "nobody in range, yet counted as ignored");
        Require(supervisor.NobodyUsesTheLink, "nobody in range, yet the link counts as used");
        Console.WriteLine("PASS: peers and followers");

        // A stall counts against the channel width; a refusal or an end does not.
        Require(Supervisor.UploadStalled(stamp + "127.0.0.1 \"POST /Upload HTTP/1.1\" 408 -"), "a stall was missed");
        Require(!Supervisor.UploadStalled(stamp + "127.0.0.1 \"POST /Upload HTTP/1.1\" 200 -"), "a finished upload");
        Require(!Supervisor.UploadStalled(stamp + "127.0.0.1 \"POST /Ask HTTP/1.1\" 408 -"), "another request");
        Require(supervisor.RadioArguments == "149 80", "the default width");
        Require(supervisor.NarrowBand() && supervisor.Width == 40, "80 -> 40");
        Require(supervisor.NarrowBand() && supervisor.Width == 20, "40 -> 20");
        Require(!supervisor.NarrowBand() && supervisor.RadioArguments == "149 20", "below 20");
        Console.WriteLine("PASS: channel width steps");

        bool slept;
        Require(AwakeClock.Credit(110, out slept) == 110 && !slept, "a normal tick");
        Require(AwakeClock.Credit(4000, out slept) == 4000 && !slept, "a busy machine is not asleep");
        Require(AwakeClock.Credit(3600000, out slept) < 1000 && slept, "an hour of standby was counted");
        Console.WriteLine("PASS: clock without standby");
        return 0;
    }
}
