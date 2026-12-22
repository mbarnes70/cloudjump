using CloudJump.Voice;
using System.Diagnostics;

/// <summary>
/// E2E test harness for whisper-server provisioning over the real network.
/// Downloads the pinned whisper-server ZIP from GitHub, verifies SHA-256,
/// extracts files, and smoke-tests the extracted binary.
/// </summary>
class Program
{
    static async Task<int> Main()
    {
        Console.WriteLine("=== CloudJump WhisperServer E2E Network Test ===");
        Console.WriteLine($"Catalog URL: {WhisperServerCatalog.ServerDownloadUrl}");
        Console.WriteLine($"Expected SHA-256: {WhisperServerCatalog.ServerSha256}");
        Console.WriteLine($"Expected size: {WhisperServerCatalog.ServerSizeBytes:N0} bytes");
        Console.WriteLine();

        // Create a temporary directory for this test run
        string tempDir = Path.Combine(Path.GetTempPath(), "cloudjump-whisper-e2e", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        Console.WriteLine($"Working directory: {tempDir}");
        Console.WriteLine();

        try
        {
            // 1. Download and verify
            Console.WriteLine("--- Step 1: Download & SHA-256 verification ---");
            using var httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var downloader = new WhisperServerDownloader(httpClient, ownsClient: false);

            var progress = new Progress<DownloadProgress>(p =>
            {
                if (p.TotalBytes is { } total)
                {
                    Console.Write($"\r  Downloaded: {p.BytesReceived:N0} / {total:N0} bytes ({p.Fraction.GetValueOrDefault() * 100:F1}%)");
                }
                else
                {
                    Console.Write($"\r  Downloaded: {p.BytesReceived:N0} bytes");
                }
            });

            string exePath = await downloader.DownloadAsync(
                WhisperServerCatalog.Server,
                tempDir,
                progress,
                CancellationToken.None);

            Console.WriteLine(); // newline after progress
            Console.WriteLine($"  ✓ Download complete");
            Console.WriteLine($"  ✓ SHA-256 verified");
            Console.WriteLine($"  ✓ Extracted to: {exePath}");
            Console.WriteLine();

            // 2. Verify file layout
            Console.WriteLine("--- Step 2: Verify extracted file layout ---");
            var allFiles = Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories);
            Console.WriteLine($"  Files in temp directory ({allFiles.Length} total):");
            foreach (var file in allFiles.OrderBy(f => f))
            {
                var rel = file.Substring(tempDir.Length + 1);
                var fi = new FileInfo(file);
                Console.WriteLine($"    {rel} ({fi.Length:N0} bytes)");
            }

            // Check for required files at root (no Release/ subdirectory)
            string exeFile = Path.Combine(tempDir, "whisper-server.exe");
            string whisperDll = Path.Combine(tempDir, "whisper.dll");
            var ggmlDlls = Directory.GetFiles(tempDir, "ggml*.dll");

            bool layoutOk = true;
            if (!File.Exists(exeFile))
            {
                Console.WriteLine($"  ✗ MISSING: whisper-server.exe at root");
                layoutOk = false;
            }
            else
            {
                Console.WriteLine($"  ✓ whisper-server.exe present at root");
            }

            if (!File.Exists(whisperDll))
            {
                Console.WriteLine($"  ✗ MISSING: whisper.dll at root");
                layoutOk = false;
            }
            else
            {
                Console.WriteLine($"  ✓ whisper.dll present at root");
            }

            if (ggmlDlls.Length == 0)
            {
                Console.WriteLine($"  ✗ MISSING: ggml*.dll at root");
                layoutOk = false;
            }
            else
            {
                Console.WriteLine($"  ✓ ggml*.dll present at root ({ggmlDlls.Length} files)");
            }

            if (Directory.Exists(Path.Combine(tempDir, "Release")))
            {
                Console.WriteLine($"  ✗ FAIL: Release/ subdirectory should not exist (prefix not stripped)");
                layoutOk = false;
            }
            else
            {
                Console.WriteLine($"  ✓ No Release/ subdirectory (prefix correctly stripped)");
            }

            if (!layoutOk)
            {
                Console.WriteLine();
                Console.WriteLine("FAIL: File layout verification failed");
                return 1;
            }
            Console.WriteLine();

            // 3. Smoke test the binary
            Console.WriteLine("--- Step 3: Smoke-test whisper-server.exe ---");
            Console.WriteLine($"  Running: {exeFile} --help");
            Console.WriteLine();

            var psi = new ProcessStartInfo
            {
                FileName = exeFile,
                Arguments = "--help",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = tempDir
            };

            using var process = Process.Start(psi);
            if (process == null)
            {
                Console.WriteLine("  ✗ FAIL: Failed to start process");
                return 1;
            }

            // Drain the redirected pipes FIRST (async), then wait — waiting on
            // exit before draining can deadlock when the child's output exceeds
            // the pipe buffer (observed once with the full --help output).
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            // Wait up to 10 seconds
            bool exited = process.WaitForExit(10000);

            if (!exited)
            {
                try { process.Kill(); } catch { }
                await Task.WhenAny(stdoutTask, stderrTask, Task.Delay(5000));
                Console.WriteLine("  ✗ FAIL: Process did not exit within 10 seconds (timeout)");
                return 1;
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;

            Console.WriteLine($"  Exit code: {process.ExitCode}");
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                Console.WriteLine($"  Stdout:");
                foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    Console.WriteLine($"    {line}");
                }
            }
            if (!string.IsNullOrWhiteSpace(stderr))
            {
                Console.WriteLine($"  Stderr:");
                foreach (var line in stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    Console.WriteLine($"    {line}");
                }
            }

            // The binary started successfully (DLLs resolved) if we got here without a crash
            // Exit code 0 or 1 is typical for --help (some tools return 1 for --help)
            // What matters is it didn't crash with DLL-not-found (exit code 0xC0000135)
            if (process.ExitCode == unchecked((int)0xC0000135))
            {
                Console.WriteLine();
                Console.WriteLine("  ✗ FAIL: DLL resolution failed (STATUS_DLL_NOT_FOUND)");
                return 1;
            }

            Console.WriteLine();
            Console.WriteLine("  ✓ Binary started successfully (DLLs resolved)");
            Console.WriteLine();
            Console.WriteLine("=== ALL CHECKS PASSED ===");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            Console.WriteLine($"  ✗ FAIL: {ex.GetType().Name}: {ex.Message}");
            if (ex.InnerException != null)
            {
                Console.WriteLine($"    Inner: {ex.InnerException.Message}");
            }
            Console.WriteLine();
            Console.WriteLine("=== TEST FAILED ===");
            return 1;
        }
        finally
        {
            // Optionally clean up (comment out to inspect files on failure)
            // try { Directory.Delete(tempDir, recursive: true); } catch { }
            Console.WriteLine($"Temp directory preserved for inspection: {tempDir}");
        }
    }
}
