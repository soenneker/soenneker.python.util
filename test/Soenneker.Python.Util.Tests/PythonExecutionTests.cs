using Soenneker.Utils.MemoryStream;
using Microsoft.Extensions.Logging.Abstractions;
using Soenneker.Utils.File.Abstract;
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Soenneker.Python.Util.Abstract;
using Soenneker.Python.Util.Registrars;

namespace Soenneker.Python.Util.Tests;

public sealed class PythonExecutionTests
{
    private static readonly IFileUtil _files = new Soenneker.Utils.File.FileUtil(NullLogger<Soenneker.Utils.File.FileUtil>.Instance, new MemoryStreamUtil());

    private static ServiceProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPythonUtilAsSingleton();
        return services.BuildServiceProvider();
    }

    private static async ValueTask<string> Interpreter(IPythonUtil python, CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable("DOCTR_TEST_PYTHON") is { Length: > 0 } path)
            return path;
        return (await python.Run(OperatingSystem.IsWindows() ? "py" : "python3",
            OperatingSystem.IsWindows() ? ["-3.11", "-c", "import sys; print(sys.executable)"] : ["-c", "import sys; print(sys.executable)"],
            TimeSpan.FromSeconds(10), cancellationToken: cancellationToken)).Trim();
    }

    [Test]
    public async Task FailureIncludesOnlyLastFortyErrorLines(CancellationToken cancellationToken)
    {
        await using ServiceProvider provider = CreateProvider();
        var python = provider.GetRequiredService<IPythonUtil>();
        string interpreter = await Interpreter(python, cancellationToken);
        const string script = "import sys\nfor i in range(100): print(i, file=sys.stderr)\nsys.exit(1)";
        try
        {
            await python.Run(interpreter, ["-c", script], cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            string[] lines = exception.Message.Split(Environment.NewLine);
            if (lines.Length != 41) throw;
            for (int i = 1; i <= 40; i++)
                if (lines[i] != (i + 59).ToString()) throw;
            return;
        }

        throw new Exception("Expected a nonzero exit code.");
    }

    [Test]
    public async Task SessionRejectsSurplusOutput(CancellationToken cancellationToken)
    {
        await using ServiceProvider provider = CreateProvider();
        var python = provider.GetRequiredService<IPythonUtil>();
        const string script = "import sys\nfor line in sys.stdin:\n print(line.strip())\n print('surplus')";
        await using IPythonSession session = await python.StartSession(await Interpreter(python, cancellationToken: cancellationToken), script, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await Assert.That(await session.Exchange("first", timeout.Token)).IsEqualTo("first");
        // Allow the second line to reach the idle session.
        await Task.Delay(250, timeout.Token);
        try
        {
            await session.Exchange("second", timeout.Token);
        }
        catch (InvalidOperationException error) when (error.Message.Contains("Unexpected Python stdout", StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException("A surplus response was accepted.");
    }

    [Test]
    public async Task ScriptArgumentsRoundTripAndStderrDoesNotPolluteStdout(CancellationToken cancellationToken)
    {
        await using ServiceProvider provider = CreateProvider();
        var python = provider.GetRequiredService<IPythonUtil>();
        string interpreter = await Interpreter(python, cancellationToken: cancellationToken);
        string[] arguments = ["", "a b", "résumé 中文", "quote\"inside", "C:\\path with spaces\\", "$(literal); & |", "line\nbreak"];
        string output = await python.RunScript(interpreter, "import json, sys; print('diagnostic', file=sys.stderr); print(json.dumps(sys.argv[1:]))",
            arguments, TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);
        string[] actual = JsonSerializer.Deserialize<string[]>(output)!;
        for (int i = 0; i < arguments.Length; i++)
            await Assert.That(actual[i]).IsEqualTo(arguments[i]);
    }

    [Test]
    public async Task ScriptFailureIncludesStderrAndTemporaryScriptIsRemoved(CancellationToken cancellationToken)
    {
        await using ServiceProvider provider = CreateProvider();
        var python = provider.GetRequiredService<IPythonUtil>();
        string marker = Path.GetTempFileName();
        try
        {
            try
            {
                await python.RunScript(await Interpreter(python, cancellationToken: cancellationToken),
                    "import pathlib, sys; pathlib.Path(sys.argv[1]).write_text(__file__, encoding='utf-8'); print('expected failure', file=sys.stderr); sys.exit(7)",
                    [marker], TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);
                throw new Exception("Expected a failed Python execution.");
            }
            catch (InvalidOperationException error)
            {
                await Assert.That(error.Message).Contains("code 7");
                await Assert.That(error.Message).Contains("expected failure");
            }
            await Assert.That(await _files.Exists(await _files.Read(marker, cancellationToken: cancellationToken), cancellationToken)).IsFalse();
        }
        finally { await _files.Delete(marker); }
    }

    [Test]
    public async Task SessionRetainsStateAndSerializesConcurrentExchanges(CancellationToken cancellationToken)
    {
        await using ServiceProvider provider = CreateProvider();
        var python = provider.GetRequiredService<IPythonUtil>();
        const string script = "import sys\ncount = 0\nfor line in sys.stdin:\n count += 1\n print(str(count) + ':' + line.strip(), flush=True)\n";
        await using IPythonSession session = await python.StartSession(await Interpreter(python, cancellationToken: cancellationToken), script, cancellationToken: cancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string[] responses = await Task.WhenAll(session.Exchange("first", timeout.Token).AsTask(), session.Exchange("second", timeout.Token).AsTask());
        await Assert.That(responses[0]).IsEqualTo("1:first");
        await Assert.That(responses[1]).IsEqualTo("2:second");
    }

    [Test]
    public async Task TimeoutKillsProcessAndCleansScript(CancellationToken cancellationToken)
    {
        await using ServiceProvider provider = CreateProvider();
        var python = provider.GetRequiredService<IPythonUtil>();
        string marker = Path.GetTempFileName();
        try
        {
            try
            {
                await python.RunScript(await Interpreter(python, cancellationToken: cancellationToken),
                    "import pathlib, sys, time; pathlib.Path(sys.argv[1]).write_text(__file__, encoding='utf-8'); time.sleep(60)",
                    [marker], TimeSpan.FromSeconds(1), cancellationToken: cancellationToken);
                throw new Exception("Expected a timeout.");
            }
            catch (TimeoutException) { }
            await Assert.That(await _files.Exists(await _files.Read(marker, cancellationToken: cancellationToken), cancellationToken)).IsFalse();
        }
        finally { await _files.Delete(marker); }
    }
}
