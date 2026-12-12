using System.Text;
Console.OutputEncoding = Encoding.UTF8;
string cmd = args.FirstOrDefault() ?? "";
switch (cmd)
{
    case "echo": Console.WriteLine(string.Join("|", args.Skip(1))); break;
    case "block": await Task.Delay(60000); break;
    case "noise": Console.Write(new string('x', 300000)); Console.Error.Write(new string('y', 300000)); break;
    case "input": Console.WriteLine(Console.ReadLine()?.Length); break;
    case "version": Console.WriteLine("Android Debug Bridge\nVersion 37 (test)"); break;
    case "--version": Console.WriteLine("scrcpy 4.1 (test)"); break;
    case "--help": Console.WriteLine("--new-display --start-app --list-apps --keep-active"); break;
    case "devices":
        Console.WriteLine("List of devices attached");
        if (Environment.GetEnvironmentVariable("AL_EMPTY") != "1")
        {
            Console.WriteLine("192.168.1.24:37821 device model:Pixel_9_Pro transport_id:1");
            Console.WriteLine("pixel._adb-tls-connect._tcp device model:Pixel_9_Pro transport_id:2");
        }
        break;
    case "mdns": Console.WriteLine("pixel _adb-tls-connect._tcp. 192.168.1.24:37821\npixel _adb-tls-pairing._tcp. 192.168.1.24:41259"); break;
    case "pair": if (Console.ReadLine() == "001234") Console.WriteLine("Successfully paired [guid=pixel]"); else return 1; break;
    case "connect": Console.WriteLine("connected"); break;
    case "-s":
        if (args.Contains("logcat"))
        {
            Console.WriteLine("D FOTA: UnknownHostException");
            await Task.Delay(60000);
        }
        else if (args.Contains("pull")) File.WriteAllText(args[^1], "test");
        else Console.WriteLine("test network");
        break;
    default:
        if (args.Contains("--list-apps"))
        {
            Console.WriteLine("[server] INFO: List of apps:");
            foreach (string app in new[] { "Chrome", "Telegram", "Настройки" }) Console.WriteLine($" - {app,-30} org.test.app{app.Length}");
        }
        else if (cmd.StartsWith("--serial="))
        {
            Console.WriteLine(string.Join(" ", args));
            await Task.Delay(8500);
        }
        else return 1;
        break;
}
return 0;
