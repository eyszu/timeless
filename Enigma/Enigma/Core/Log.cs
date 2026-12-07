namespace Enigma;

internal static class Log
{
    private static readonly bool Color = !Console.IsErrorRedirected && Environment.GetEnvironmentVariable("NO_COLOR") == null;
    private static readonly object Gate = new();

    private static string Paint(string code, string text) => Color ? $"\u001b[{code}m{text}\u001b[0m" : text;

    public static string Dim(string s) => Paint("2", s);

    public static string Bold(string s) => Paint("1", s);

    public static string Red(string s) => Paint("31", s);

    public static string Yellow(string s) => Paint("33", s);

    public static string Green(string s) => Paint("32", s);

    public static string Cyan(string s) => Paint("36", s);

    public static void Error(string text)
    {
        lock (Gate)
        {
            Console.Error.WriteLine($"{Dim("[enigma]")} {Red("error")} {text}");
        }
    }

    public static void Warn(string text)
    {
        lock (Gate)
        {
            Console.Error.WriteLine($"{Dim("[enigma]")} {Yellow("warn")}  {text}");
        }
    }

    public static void Info(string text)
    {
        lock (Gate)
        {
            Console.Out.WriteLine(text);
        }
    }
}
