public sealed class CheckInput
{
    [DisplayName("Heron checkout")]
    public string HeronRoot { get; init; } = "../..";
    [DisplayName("Nest checkout")]
    public string NestRoot { get; init; } = "../../../../Nest";
}

[DisplayName("Audit Heron and Nest")]
async Task Check(CheckInput input, PregelNodeContext context, CancellationToken token)
{
    var output = Path.Combine(context.WorkingDirectory, "artifacts");
    var start = new ProcessStartInfo("python") { WorkingDirectory = ScriptDirectory, UseShellExecute = false };
    start.ArgumentList.Add("-B");
    start.ArgumentList.Add("audit.py");
    start.ArgumentList.Add(Path.GetFullPath(input.HeronRoot, ScriptDirectory));
    start.ArgumentList.Add(Path.GetFullPath(input.NestRoot, ScriptDirectory));
    start.ArgumentList.Add(output);
    context.Log(Path.Combine(output, "index.html"));
    await ProcessExecution.RunCheckedAsync(start, context, token);
}
return Pregel.Define<CheckInput>("HeronNestLanguageAudit").Then(Check).Compile();
