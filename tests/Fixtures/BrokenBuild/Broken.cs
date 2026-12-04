namespace BrokenBuild;

// T-FIE-20 fixture: the statement below omits its semicolon on purpose (error CS1002: ; expected).
public static class Broken
{
    public static int Value()
    {
        var value = 42
        return value;
    }
}
