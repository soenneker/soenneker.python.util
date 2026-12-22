using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Python.Util.Abstract;
using Soenneker.Utils.Process.Dtos;

namespace Soenneker.Python.Util;

public sealed partial class PythonUtil
{
    public async ValueTask<string> Run(string pythonPath, IEnumerable<string> arguments, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pythonPath);
        ArgumentNullException.ThrowIfNull(arguments);
        if (timeout.HasValue && (timeout.Value <= TimeSpan.Zero || timeout.Value.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        using CancellationTokenSource? execution = timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        if (timeout.HasValue)
            execution!.CancelAfter(timeout.Value);
        const int errorLineLimit = 40;
        var stdout = new List<string>();
        var stderr = new Queue<string>();

        // Each redirected stream has one reader. WaitForExitAsync drains both before we read the buffers.
        void CaptureError(string line)
        {
            if (stderr.Count == errorLineLimit)
                stderr.Dequeue();
            stderr.Enqueue(line);
        }

        using System.Diagnostics.Process? process = await _processUtil.StartDetached(new ProcessStartDto
        {
            FileName = pythonPath, ArgumentList = arguments.ToArray(), Log = false,
            EnvironmentVariables = PythonEnvironmentVariables(),
            OutputCallback = stdout.Add, ErrorCallback = CaptureError
        }, execution?.Token ?? cancellationToken).ConfigureAwait(false);
        if (process is null)
            throw new InvalidOperationException($"Could not start Python interpreter '{pythonPath}'.");
        // Process.Util handles cancellation. Drain its callbacks before disposing the process handle.
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (execution?.IsCancellationRequested == true)
            throw new TimeoutException($"Python execution exceeded {timeout}.");
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Python exited with code {process.ExitCode}.{Environment.NewLine}{string.Join(Environment.NewLine, stderr)}");
        return string.Join(Environment.NewLine, stdout);
    }

    public async ValueTask<string> RunScript(string pythonPath, string script, IEnumerable<string>? arguments = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        string directory = await _directoryUtil.CreateTempDirectory(cancellationToken).ConfigureAwait(false);
        string path = Path.Combine(directory, "script.py");
        try
        {
            await _fileUtil.Write(path, script, log: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            return await Run(pythonPath, new[] { "-u", path }.Concat(arguments ?? []), timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await _directoryUtil.DeleteIfExists(directory, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public ValueTask<IPythonSession> StartSession(string pythonPath, string script, CancellationToken cancellationToken = default)
        => PythonSession.Start(_processUtil, _fileUtil, _directoryUtil, pythonPath, script, cancellationToken);

    public async ValueTask<string> EnsureVirtualEnvironment(string pythonPath, string directory, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = Path.GetFullPath(directory);
        string interpreter = Path.Combine(fullPath, OperatingSystem.IsWindows() ? "Scripts" : "bin",
            OperatingSystem.IsWindows() ? "python.exe" : "python");
        if (await _fileUtil.Exists(interpreter, cancellationToken).ConfigureAwait(false))
            return interpreter;

        await Run(pythonPath, ["-m", "venv", fullPath], timeout, cancellationToken).ConfigureAwait(false);
        if (!await _fileUtil.Exists(interpreter, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException($"Virtual environment creation did not produce '{interpreter}'.");
        return interpreter;
    }

    public async ValueTask InstallPackages(string pythonPath, IEnumerable<string> packages, string? indexUrl = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packages);
        string[] specifications = packages.ToArray();
        if (specifications.Length == 0 || specifications.Any(p => string.IsNullOrWhiteSpace(p) || p.StartsWith('-') || p.Contains('\0')))
            throw new ArgumentException("Provide package specifications; pip options are not accepted.", nameof(packages));
        var arguments = new List<string>(specifications.Length + (indexUrl is null ? 4 : 6)) { "-m", "pip", "install", "--disable-pip-version-check" };
        if (indexUrl is not null)
        {
            if (!Uri.TryCreate(indexUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("The package index must be an absolute HTTPS URL.", nameof(indexUrl));
            arguments.Add("--index-url");
            arguments.Add(indexUrl);
        }
        arguments.AddRange(specifications);
        await Run(pythonPath, arguments, timeout, cancellationToken).ConfigureAwait(false);
    }

    internal static Dictionary<string, string> PythonEnvironmentVariables() => new()
    {
        ["PYTHONUTF8"] = "1", ["PYTHONIOENCODING"] = "utf-8"
    };
}
