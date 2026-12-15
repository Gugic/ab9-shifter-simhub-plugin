using System;
using System.Diagnostics;
using System.Threading;
using AB9ActiveShifter.Output;

// Exercises the actual production sender against a separate native bridge; no AB9, Wine or FFB.
int port = args.Length > 0 ? int.Parse(args[0]) : 29709;
var output = new LinuxUdpGearOutput("127.0.0.1", port);
void Pump(int milliseconds)
{
    var clock = Stopwatch.StartNew();
    while (clock.ElapsedMilliseconds < milliseconds) { output.Service(); Thread.Sleep(2); }
}
void Connect()
{
    var clock = Stopwatch.StartNew();
    while (!output.IsConnected && clock.ElapsedMilliseconds < 5000)
    {
        output.Connect();
        Pump(10);
    }
    if (!output.IsConnected) throw new Exception(output.LastError);
}
try
{
    Connect();
    if (args.Length > 1 && args[1] == "--restart")
    {
        output.SetGear(3);
        Pump(100);
        Console.WriteLine("RESTART_NOW");
        // Check after every service call. A receiver restarted at once answers the first neutral
        // snapshot after the lease expires, so the loss can last a single call and a check made
        // only between longer pumps never sees it.
        var clock = Stopwatch.StartNew();
        while (output.IsConnected && clock.ElapsedMilliseconds < 5000) { output.Service(); Thread.Sleep(2); }
        if (output.IsConnected) throw new Exception("Restart test did not lose the bridge");
        Console.WriteLine("LOST");
        Connect();
        output.SetGear(3); // The engine's connection manager restores a fresh held gear here.
        Pump(100);
        Console.WriteLine("RESTORED");
    }
    else
    {
        foreach (int gear in new[] { 1, 0, 2, 3, 8, 0, 11, 12, 13, 14, 0 })
        {
            output.SetGear(gear);
            Pump(60);
        }
        foreach (int button in new[] { 9, 10 })
        {
            output.SetButton(button, true);
            Pump(120);
            output.SetButton(button, false);
            Pump(40);
        }
        output.SetHandbrake(10000);
        Pump(60);
    }
    output.ReleaseAll();
    Pump(40);
    if (!output.IsConnected) throw new Exception(output.LastError);
    Console.WriteLine("PASS: production C# sender received native bridge acknowledgements");
}
finally { output.Disconnect(); }
