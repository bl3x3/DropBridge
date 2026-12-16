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

        DateTime ready = DateTime.UtcNow;
        var activity = new ReceiveActivity();
        const string one = "{\"event\":\"uploads\",\"active\":1}";
        const string end = "{\"event\":\"uploads\",\"active\":0}";
        activity.Read(one, ready.AddSeconds(1));
        activity.Read("{\"event\":\"uploads\",\"active\":2}", ready.AddSeconds(2));
        activity.Read(stamp + "127.0.0.1 \"POST /Upload HTTP/1.1\" 503 -", ready.AddSeconds(3));
        Require(activity.Busy && !activity.TakeStalled(), "rejected request changed active uploads");
        activity.Read("{\"event\":\"uploads\",\"active\":1,\"stalled\":true}", ready.AddSeconds(4));
        Require(activity.TakeStalled() && !activity.TakeStalled(), "timeout should be consumed once");
        DateTime later = ready.AddMinutes(11);
        Require(activity.Busy && activity.QuietSeconds(ready, later) < 0, "long upload lost protection");
        activity.Read(end, later);
        Require(!activity.Busy && activity.QuietSeconds(ready, later.AddSeconds(9)) == 9, "last upload sets clock");
        activity.Touch(later.AddSeconds(10));
        Require(activity.QuietSeconds(ready, later.AddSeconds(12)) == 2, "new activity did not defer refresh");
        activity.Read(one, later.AddSeconds(14));
        Require(activity.QuietSeconds(ready, later.AddHours(2)) < 0, "previous completion restarted an active transfer");
        activity.Read(null, later.AddHours(2));
        Require(!activity.Busy && activity.QuietSeconds(ready, later.AddHours(3)) < 0, "EOF leaked transfer state");
        Console.WriteLine("PASS: overlapping uploads, rejection, stall, long transfer and EOF");
        activity.Read(one, ready.AddSeconds(1));
        activity.Read(end, ready.AddSeconds(4));
        activity.Read("{\"event\":\"waiting\",\"count\":1}", ready.AddSeconds(7));
        Require(!activity.Busy && activity.Protected, "waiting counted as bandwidth");
        Require(activity.QuietSeconds(ready, ready.AddSeconds(19)) < 0, "12s gap allowed refresh");
        Require(activity.Pause(delegate { throw new Exception("command during wait"); }) == null, "paused");
        activity.Read("{\"event\":\"waiting\",\"count\":0}", ready.AddSeconds(37));
        Require(activity.QuietSeconds(ready, ready.AddSeconds(40)) == 3, "expiry did not restart clock");
        bool released = false;
        Action resume = activity.Pause(delegate(string command) {
            if (command.StartsWith("pause "))
                activity.Read("{\"event\":\"paused\",\"idle\":true,\"id\":\"" + command.Substring(6) + "\"}", ready);
            else released = command.StartsWith("resume ");
            return true;
        });
        Require(resume != null, "idle acknowledgement lost");
        resume();
        Require(released, "admission did not resume");
        activity.Read(null, ready);
        Console.WriteLine("PASS: approval gap, expiry and idle handshake");
        const string down = "{\"event\":\"mdns\",\"degraded\":true}";
        const string up = "{\"event\":\"mdns\",\"degraded\":false}";
        activity.Read(one, ready);
        Require(activity.Read(down, ready) && activity.DiscoveryDegraded, "mDNS error was missed");
        activity.Read("{\"event\":\"mdns\",\"degraded\":\"false\"}", ready);
        Require(activity.DiscoveryDegraded && activity.Busy, "invalid mDNS event changed state");
        Require(activity.Read(up, ready) && !activity.DiscoveryDegraded && activity.Busy, "mDNS recovery");
        activity.Read(down, ready);
        activity.Read(null, ready);
        Require(!activity.DiscoveryDegraded, "stale mDNS alert after EOF");
        Console.WriteLine("PASS: mDNS failure, recovery and EOF");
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
