using System.Diagnostics;
using System.Text.Json;

// args <value>…   one JSON string per argument, as received
// tree <file>     starts a grandchild, writes "<child pid> <grandchild pid>" to <file>, sleeps;
//                 the grandchild sleeps too
// sleep           sleeps
// output          writes a marker to stdout and stderr, exits 0
switch (args.FirstOrDefault())
{
    case "args":
        foreach (var argument in args.Skip(1))
            Console.WriteLine(JsonSerializer.Serialize(argument));
        return 0;

    case "tree":
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        info.ArgumentList.Add(typeof(Program).Assembly.Location);
        info.ArgumentList.Add("sleep");
        var grandchild = Process.Start(info)!;
        // Written to a temporary name then moved, so the test never reads half of it.
        File.WriteAllText(args[1] + ".tmp", $"{Environment.ProcessId} {grandchild.Id}");
        File.Move(args[1] + ".tmp", args[1]);
        Thread.Sleep(Timeout.Infinite);
        return 0;

    case "sleep":
        Thread.Sleep(Timeout.Infinite);
        return 0;

    case "output":
        Console.WriteLine("OUTPUT-MARKER-STDOUT");
        Console.Error.WriteLine("OUTPUT-MARKER-STDERR");
        return 0;

    default:
        Console.Error.WriteLine("usage: args <value>… | tree <file> | sleep | output");
        return 2;
}
