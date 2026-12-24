using MemBench;

// one program, no options needed:
//   membench SERVER          the network test plan against a memserve server
//   membench system          how fast this machine is
//   membench impact APP      what an app costs this machine
//   membench compare A B     two saved runs
// a URL or file path runs one network or file test with the options in --help
switch (args)
{
    case ["--version" or "-V" or "version"]:
        Console.WriteLine($"membench {Output.Version}");
        return 0;
    case ["system"]:
        return new SystemBench(null).Run();
    case ["impact", "--", _, ..]:
        return new SystemBench(args[2..]).Run();
    case ["impact", var first, ..] when !first.StartsWith('-'):
        return new SystemBench(args[1..]).Run();
    case ["compare", var a, var b]:
        return Compare.Run(a, b);
    case ["system" or "impact" or "compare", ..]:
        Console.Error.WriteLine("""
            Usage: membench system
                   membench impact <command> [arguments]     e.g. membench impact ffmpeg -i in.mp4 -f null -
                   membench impact "<shell command line>"
                   membench impact pid:<process id>          pauses a running process for the "off" half
                   membench impact container:<name>          pauses a Docker or Podman container for the "off" half
                   membench compare <results folder A> <results folder B>
            """);
        return 2;
}
if (args.Length == 1 && IsServer(args[0])) return new Suite(args[0]).Run();

BenchOptions o;
try { o = BenchOptions.Parse(args); }
catch (Exception e) when (e is ArgumentException or FormatException or UriFormatException) { Console.Error.WriteLine(e.Message); return 2; }
return new Bench(o).Run();

static bool IsServer(string a) =>
    !a.StartsWith('-') && !a.Contains("://") && !a.Contains('/') && !a.Contains('\\') && !File.Exists(a) && !Directory.Exists(a);
