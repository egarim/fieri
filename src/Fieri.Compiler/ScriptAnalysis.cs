using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
namespace Fieri.Compiler;
public sealed record ScriptFinding(string Id, string Severity, string Message, int Line, int Column);
public static class ScriptAnalysis
{
    // Compilation diagnostics only. Never executes scripts and is not a security boundary.
    public static ScriptFinding[] Analyze(string source, CancellationToken token = default)
    {
        var script = CSharpScript.Create(source, ScriptOptions.Default);
        return script.Compile(token).Select(d =>
        {
            var p = d.Location.GetLineSpan().StartLinePosition;
            return new ScriptFinding(d.Id, d.Severity.ToString(), d.GetMessage(), p.Line + 1, p.Character + 1);
        }).ToArray();
    }
}
