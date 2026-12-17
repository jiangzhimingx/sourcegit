using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using SourceGit.Contracts;

namespace SourceGit.RemoteClient;

public sealed record SshTarget(string User, string HostName, int Port);

// OpenSSH runs the desktop executable in askpass mode. Only a single-use challenge
// is inherited by ssh. Password bytes never enter its argv, environment or stdin.
public sealed class SshPassword : IDisposable
{
    private const string Challenge = "SOURCEGIT_SSH_CHALLENGE";
    private const string Prompt = "SOURCEGIT_SSH_PROMPT";
    private readonly SshTarget _target;
    private readonly byte[] _secret;
    private NamedPipeServerStream _pipe;

    public SshPassword(SshTarget target, string value)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new RepositoryException("Invalid SSH password.");
        _target = target;
        _secret = Encoding.UTF8.GetBytes(value);
    }

    private static string PipeName(byte[] token) => "sg-" + Convert.ToHexString(SHA256.HashData(token))[..24];

    internal void Configure(ProcessStartInfo start)
    {
        // Pin the effective endpoint, including when it was resolved from an alias.
        foreach (var arg in new[] { "-oBatchMode=no", "-oPreferredAuthentications=password",
            "-oPasswordAuthentication=yes", "-oNumberOfPasswordPrompts=1",
            $"-oHostName={_target.HostName}", $"-oUser={_target.User}", $"-oPort={_target.Port}" })
            start.ArgumentList.Add(arg);

        var executable = Environment.ProcessPath;
        if (Path.GetFileNameWithoutExtension(executable) == "dotnet")
            executable = Path.ChangeExtension(Environment.GetCommandLineArgs()[0], OperatingSystem.IsWindows() ? ".exe" : null);
        if (!File.Exists(executable))
            throw new RepositoryException("Cannot locate the SourceGit SSH password helper.");

        _pipe?.Dispose();
        var token = RandomNumberGenerator.GetBytes(32);
        _pipe = new NamedPipeServerStream(PipeName(token), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        start.Environment[Challenge] = Convert.ToHexString(token);
        start.Environment[Prompt] = $"{_target.User}@{_target.HostName}'s password:";
        start.Environment["SSH_ASKPASS"] = executable;
        start.Environment["SSH_ASKPASS_REQUIRE"] = "force";
        start.Environment.TryAdd("DISPLAY", ":0");
        _ = ServeOnceAsync(_pipe, token);
    }

    private async Task ServeOnceAsync(NamedPipeServerStream pipe, byte[] token)
    {
        try
        {
            await pipe.WaitForConnectionAsync().ConfigureAwait(false);
            var received = new byte[token.Length];
            await pipe.ReadExactlyAsync(received).ConfigureAwait(false);
            if (CryptographicOperations.FixedTimeEquals(token, received))
                await pipe.WriteAsync(_secret).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // A failed or cancelled connection may never request a password.
        }
        finally
        {
            pipe.Dispose();
        }
    }

    public static bool TryRespond(string[] args, out int exitCode)
    {
        var challenge = Environment.GetEnvironmentVariable(Challenge);
        exitCode = 1;
        if (challenge == null)
            return false;
        // Never reply to a host-key confirmation, passphrase request or another host's prompt.
        if (args.Length != 1 || args[0].TrimEnd() != Environment.GetEnvironmentVariable(Prompt) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_ASKPASS_PROMPT")) || challenge.Length != 64)
            return true;
        try
        {
            var token = Convert.FromHexString(challenge);
            using var pipe = new NamedPipeClientStream(".", PipeName(token), PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            pipe.Write(token);
            using var output = Console.OpenStandardOutput();
            pipe.CopyTo(output);
            output.WriteByte((byte)'\n');
            exitCode = 0;
        }
        catch (Exception)
        {
            // No GUI, logging or diagnostics containing credentials in askpass mode.
        }
        return true;
    }

    public void Dispose()
    {
        _pipe?.Dispose();
        CryptographicOperations.ZeroMemory(_secret);
    }
}
