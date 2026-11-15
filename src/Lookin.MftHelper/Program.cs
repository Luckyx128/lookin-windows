using System.IO.Pipes;
using Lookin.Core.Models;
using Lookin.Core.Scanning;

namespace Lookin.MftHelper;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        string? volume = null;
        string? pipeName = null;

        for (int i = 0; i < args.Length; i++)
        {
            if ((string.Equals(args[i], "--volume", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(args[i], "-v", StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < args.Length)
            {
                volume = args[++i];
            }
            else if ((string.Equals(args[i], "--pipe", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(args[i], "-p", StringComparison.OrdinalIgnoreCase)) &&
                     i + 1 < args.Length)
            {
                pipeName = args[++i];
            }
        }

        if (string.IsNullOrWhiteSpace(volume) || string.IsNullOrWhiteSpace(pipeName))
        {
            Console.Error.WriteLine("Uso: Lookin.MftHelper --volume <letra_ou_raiz> --pipe <nome_do_pipe>");
            return 1;
        }

        try
        {
            var scanner = new NtfsMftScanner();
            var result = await scanner.ScanAsync(volume, ScanMode.NtfsMftTurbo, null, CancellationToken.None).ConfigureAwait(false);

            await using var pipeClient = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            await pipeClient.ConnectAsync(10000).ConfigureAwait(false);

            result.WriteTo(pipeClient);
            await pipeClient.FlushAsync().ConfigureAwait(false);

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Erro em Lookin.MftHelper: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            return 1;
        }
    }
}
