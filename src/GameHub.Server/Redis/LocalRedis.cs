using System.ComponentModel;
using System.Diagnostics;

namespace GameHub.Server.Redis;

internal static class LocalRedis
{
    public static async Task<bool> StartAsync()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var composeFile = Path.Combine(directory.FullName, "compose.yaml");
            if (!File.Exists(composeFile) || !File.Exists(Path.Combine(directory.FullName, "GameHub.sln")))
                continue;

            var startInfo = new ProcessStartInfo("docker")
            {
                WorkingDirectory = directory.FullName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[] { "compose", "-f", composeFile, "up", "-d", "--wait", "--wait-timeout", "30", "redis" })
                startInfo.ArgumentList.Add(argument);

            try
            {
                using var process = Process.Start(startInfo)!;
                process.ErrorDataReceived += (_, error) =>
                {
                    if (error.Data is not null)
                        Console.Error.WriteLine(error.Data);
                };
                process.BeginErrorReadLine();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                    if (process.ExitCode == 0)
                        return true;

                    Console.Error.WriteLine($"Не удалось запустить Redis через Docker Compose (код {process.ExitCode}).");
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    Console.Error.WriteLine("Истекло время ожидания запуска Redis через Docker Compose.");
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) when (process.HasExited)
                    {
                    }
                }
            }
            catch (Win32Exception error)
            {
                Console.Error.WriteLine($"Не удалось выполнить Docker Compose для Redis. {error.Message}");
            }

            return false;
        }

        return false;
    }
}
