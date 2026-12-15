// Offline check of what the send window reads, says and shows.
using System;
using System.Collections.Generic;

internal static class SendTextTest
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static int Main()
    {
        Dictionary<string, object> said = SendEngine.Parse(
            "{\"event\": \"send\", \"id\": \"1\", \"state\": \"sending\", \"total\": 5000000000, \"done\": 12, \"reason\": null}");
        Require(SendText.Text(said, "state") == "sending", "state");
        Require(SendText.Number(said, "total") == 5000000000L && SendText.Number(said, "done") == 12, "numbers");
        Require(SendText.Text(said, "reason") == null && SendText.Number(said, "none") == 0, "missing fields");
        Require(SendEngine.Parse("Traceback (most recent call last):") == null && SendEngine.Parse("{") == null &&
                SendEngine.Parse("[1]") == null && SendEngine.Parse(null) == null, "not an event");
        Console.WriteLine("PASS: events");

        string json = SendEngine.Ascii(new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(
            new Dictionary<string, object> { { "files", new[] { "D:\\照片\\a \"b\".jpg" } } }));
        foreach (char c in json) Require(c < 0x7f, "beyond ASCII");
        var files = (object[])SendEngine.Parse(json)["files"];
        Require((string)files[0] == "D:\\照片\\a \"b\".jpg", "a path changed on the way");
        Console.WriteLine("PASS: commands");

        var paths = new List<string> { "D:\\a|b%.txt", "\\\\server\\共享\\c d.jpg" };
        List<string> back = SendText.Split(SendText.Join(paths));
        Require(back.Count == 2 && back[0] == paths[0] && back[1] == paths[1], "paths over the pipe");
        Require(SendText.Split("").Count == 0 && SendText.Split(null).Count == 0, "no paths");
        Require(SendText.Join(paths).IndexOf('\n') < 0 && !Activation.IsActivation(Activation.SendPrefix + "x"),
                "a request is one line and no link");
        Console.WriteLine("PASS: send-to requests");

        Require(SendText.Kind("iPhone18,1") == "iPhone" && SendText.Kind("iPad14,3") == "iPad" &&
                SendText.Kind("MacBookPro18,1") == "Mac" && SendText.Kind("Mac14,2") == "Mac" &&
                SendText.Kind(null) == "" && SendText.Kind("X") == "", "kinds");
        Require(SendText.Size(0) == "0 KB" && SendText.Size(1500) == "2 KB" &&
                SendText.Size(20000000) == "20.0 MB" && SendText.Size(1500000000) == "1.50 GB", "sizes");
        Require(SendText.Progress("x", 10000000, 40000000, 2).EndsWith("5.0 MB/s，剩余约 6 秒"), "progress");
        Require(SendText.Progress("x", 0, 40000000, 5).EndsWith("40.0 MB"), "nothing sent yet");
        Require(SendText.Duration(125) == "2 分 5 秒", "duration");
        foreach (string reason in new[] { "gone", "not_a_file", "same_name", "unreadable", "no_answer",
                                          "unreachable", "stalled", "broken" })
        {
            Require(SendText.Failure("failed", reason, "x") != SendText.Failure("failed", "?", "x"), reason);
        }
        Console.WriteLine("PASS: texts");
        return 0;
    }
}
