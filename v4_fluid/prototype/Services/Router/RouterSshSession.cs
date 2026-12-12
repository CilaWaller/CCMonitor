using System;
using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace CCMonitor.V4.Prototype.Services.Router;

/// <summary>
/// Thin SSH wrapper: one long-lived session per router, password or
/// keyboard-interactive auth, host-key pinning, bounded command timeouts.
/// </summary>
public sealed class RouterSshSession : IDisposable
{
    private readonly RouterProfile _profile;
    private SshClient? _client;

    public RouterSshSession(RouterProfile profile) => _profile = profile;

    public bool IsConnected => _client?.IsConnected == true;

    /// <summary>Classification of the last failed connect, for the page's error banner.</summary>
    public RouterLinkState Failure { get; private set; } = RouterLinkState.Error;

    /// <summary>Fingerprint observed on the last handshake (pinned when the profile had none).</summary>
    public string ObservedFingerprint { get; private set; } = string.Empty;

    public bool FingerprintMismatch { get; private set; }

    public bool Connect(string password, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrEmpty(_profile.Host))
        {
            error = "未填写地址";
            return false;
        }

        Disconnect();
        FingerprintMismatch = false;
        ObservedFingerprint = string.Empty;

        var keyboard = new KeyboardInteractiveAuthenticationMethod(_profile.User);
        keyboard.AuthenticationPrompt += (_, e) =>
        {
            foreach (var prompt in e.Prompts)
                prompt.Response = password;
        };

        var methods = new AuthenticationMethod[]
        {
            new PasswordAuthenticationMethod(_profile.User, password),
            keyboard,
        };

        var info = new ConnectionInfo(_profile.Host, _profile.Port, _profile.User, methods)
        {
            Timeout = TimeSpan.FromSeconds(8),
        };

        var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
        client.HostKeyReceived += (_, e) =>
        {
            var fingerprint = RouterProbe.FingerprintOf(e.HostKey);
            ObservedFingerprint = fingerprint;
            if (_profile.Fingerprint.Length > 0 &&
                !string.Equals(_profile.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                FingerprintMismatch = true;
                e.CanTrust = false;
                return;
            }
            e.CanTrust = true; // first contact: caller persists ObservedFingerprint after a successful login
        };

        try
        {
            client.Connect();
        }
        catch (SshAuthenticationException)
        {
            Failure = RouterLinkState.AuthFailed;
            error = "认证失败：用户名或密码被拒绝";
            client.Dispose();
            return false;
        }
        catch (SshConnectionException ex)
        {
            Failure = FingerprintMismatch ? RouterLinkState.HostKeyMismatch : RouterLinkState.Error;
            error = FingerprintMismatch ? "主机密钥已变更，已阻断连接" : $"连接失败：{ex.Message}";
            client.Dispose();
            return false;
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            Failure = RouterLinkState.Unreachable;
            error = $"网络不可达：{ex.Message}";
            client.Dispose();
            return false;
        }
        catch (Exception ex)
        {
            Failure = RouterLinkState.Error;
            error = $"连接失败：{ex.Message}";
            client.Dispose();
            return false;
        }

        if (!client.IsConnected)
        {
            error = "连接未建立";
            client.Dispose();
            return false;
        }

        if (_profile.Fingerprint.Length == 0 && ObservedFingerprint.Length > 0)
            _profile.Fingerprint = ObservedFingerprint;

        _client = client;
        return true;
    }

    /// <summary>Runs a read-only script; returns stdout (stderr merged) and the exit status.</summary>
    public string Run(string script, int timeoutSeconds, out int exitStatus, out string error)
    {
        exitStatus = -1;
        error = string.Empty;
        var client = _client;
        if (client is null || !client.IsConnected)
        {
            error = "会话已断开";
            return string.Empty;
        }

        try
        {
            // Raw C# string literals preserve the source file's Windows line endings.
            using var command = client.CreateCommand(script.Replace("\r\n", "\n", StringComparison.Ordinal));
            command.CommandTimeout = TimeSpan.FromSeconds(timeoutSeconds);
            var result = command.Execute();
            exitStatus = command.ExitStatus ?? -1;
            if (!string.IsNullOrEmpty(command.Error) && string.IsNullOrEmpty(result))
                error = command.Error.Trim();
            return result ?? string.Empty;
        }
        catch (SshOperationTimeoutException)
        {
            error = "命令超时";
            return string.Empty;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return string.Empty;
        }
    }

    public void Disconnect()
    {
        try
        {
            if (_client is { IsConnected: true }) _client.Disconnect();
        }
        catch
        {
            // ignore: session is being thrown away
        }
        finally
        {
            _client?.Dispose();
            _client = null;
        }
    }

    public void Dispose() => Disconnect();
}
