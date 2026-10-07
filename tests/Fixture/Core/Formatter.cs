namespace Core;

public interface IGreeter
{
    string Greet(string name);
}

public class Formatter
{
    public string Format(int value) => $"int:{value}";

    public string Format(string value) => $"str:{value}";
}

public static class StringExtensions
{
    public static string Shout(this string s) => s.ToUpperInvariant();
}
