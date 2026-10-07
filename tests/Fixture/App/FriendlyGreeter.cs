using Core;

namespace App;

public class FriendlyGreeter : IGreeter
{
    private readonly Formatter _formatter = new();

    // `var` + overload + extension method from another project: only resolvable with types.
    public string Greet(string name)
    {
        var f = _formatter;
        return f.Format(name).Shout();
    }

    // Same method name, different overload.
    public string Count(int n) => _formatter.Format(n);
}

public static class Runner
{
    // Interface dispatch: calls IGreeter.Greet, implemented by FriendlyGreeter.
    public static string Run(IGreeter greeter) => greeter.Greet("x");
}
