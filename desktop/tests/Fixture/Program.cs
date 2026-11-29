using System.Text.Json;

Console.WriteLine(JsonSerializer.Serialize(args));
Console.Error.WriteLine("fixture stderr");
if (args.Contains("ignore-cancel")) await Task.Delay(Timeout.InfiniteTimeSpan);
if (args.Contains("receive-cancel"))
{
    var command = await Console.In.ReadLineAsync();
    var eof = await Console.In.ReadLineAsync() is null;
    Console.WriteLine($"stdin={command}; eof={eof}");
    return command == "cancel" && eof ? 130 : 1;
}
return args.Contains("fail") ? 7 : 0;
