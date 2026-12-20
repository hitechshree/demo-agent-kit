using System.ComponentModel;
using System.Diagnostics;

namespace DemoAgent.Ingestion.Slides;

/// <summary>
/// PPTX to PDF with LibreOffice headless (<c>soffice --headless --convert-to pdf</c>, ADR 0032). Each conversion runs in a
/// fresh temporary directory with its own LibreOffice profile (no shared state between tenants), with no shell, and
/// is killed after <see cref="SlideLimits.ConversionTimeout"/>. The binary is <c>SOFFICE_PATH</c> (default
/// <c>soffice</c> on PATH); the Ingestion image installs LibreOffice. Without it, PPTX decks fail with a message that
/// asks for a PDF; PDF decks never need it.
/// </summary>
internal sealed partial class SofficeDocumentConverter(string executable, SlideLimits limits, ILogger<SofficeDocumentConverter> logger)
    : IDocumentConverter
{
    public const string Unavailable = "PPTX conversion is not available on this server; upload the deck as a PDF.";

    public async Task<byte[]> ConvertToPdfAsync(byte[] presentation, string extension, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        var work = Directory.CreateTempSubdirectory("deck-");
        try
        {
            var input = Path.Combine(work.FullName, "deck" + (extension == ".ppt" ? ".ppt" : ".pptx"));
            await File.WriteAllBytesAsync(input, presentation, ct).ConfigureAwait(false);
            await RunAsync(StartInfo(work.FullName, input), ct).ConfigureAwait(false);
            var output = Path.Combine(work.FullName, "deck.pdf");
            if (!File.Exists(output))
            {
                throw new IngestionException("The presentation could not be converted to PDF.");
            }

            var info = new FileInfo(output);
            if (info.Length > limits.MaxPdfBytes)
            {
                throw new IngestionException("The converted deck is too large.");
            }

            return await File.ReadAllBytesAsync(output, ct).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(work);
        }
    }

    internal ProcessStartInfo StartInfo(string workDir, string input)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
        {
            "--headless", "--norestore", "--nologo", "--nodefault", "--nolockcheck",
            "-env:UserInstallation=" + new Uri(Path.Combine(workDir, "profile")).AbsoluteUri,
            "--convert-to", "pdf", "--outdir", workDir, input,
        })
        {
            info.ArgumentList.Add(arg);
        }

        return info;
    }

    private async Task RunAsync(ProcessStartInfo info, CancellationToken ct)
    {
        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            LogMissing(executable);
            throw new IngestionException(Unavailable);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limits.ConversionTimeout);
        // Drain the pipes so a chatty converter cannot block on a full buffer; the output is not logged (document text).
        var drain = Task.WhenAll(process.StandardOutput.ReadToEndAsync(timeout.Token), process.StandardError.ReadToEndAsync(timeout.Token));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await drain.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new IngestionException("Converting the presentation took too long.");
        }

        if (process.ExitCode != 0)
        {
            LogFailed(process.ExitCode);
            throw new IngestionException("The presentation could not be converted to PDF.");
        }
    }

    private static void TryDelete(DirectoryInfo directory)
    {
        try
        {
            directory.Delete(recursive: true);
        }
        catch (IOException)
        {
            // A converter still holding a file: the OS temp cleaner removes it later.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "LibreOffice ({Executable}) is not installed; PPTX decks cannot be converted")]
    private partial void LogMissing(string executable);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LibreOffice conversion exited with {ExitCode}")]
    private partial void LogFailed(int exitCode);
}
