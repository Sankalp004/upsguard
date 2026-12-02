using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace UPSGuard.Core.Notify;

/// <summary>
/// Minimal SMTP client. System.Net.Mail.SmtpClient cannot do implicit TLS
/// (port 465), and the Python build supports both modes, so the conversation
/// is spoken directly over TcpClient / SslStream.
/// </summary>
internal static class SmtpSender
{
    public static async Task SendAsync(
        string host,
        int port,
        bool implicitTls,
        bool startTls,
        string username,
        string password,
        string from,
        string to,
        string subject,
        string body,
        TimeSpan budget,
        CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(budget);
        var ct = cts.Token;

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port <= 0 ? 587 : port, ct).ConfigureAwait(false);

        Stream stream = tcp.GetStream();
        if (implicitTls)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(host).ConfigureAwait(false);
            stream = ssl;
        }

        var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
        var writer = new StreamWriter(stream, Encoding.ASCII, 4096, leaveOpen: true)
        {
            NewLine = "\r\n",
            AutoFlush = true,
        };

        try
        {
            await ExpectAsync(reader, "220").ConfigureAwait(false);

            var hostname = Environment.MachineName;
            await CommandAsync(reader, writer, $"EHLO {hostname}", "250").ConfigureAwait(false);

            if (!implicitTls && startTls)
            {
                await CommandAsync(reader, writer, "STARTTLS", "220").ConfigureAwait(false);
                reader.Dispose();
                writer.Dispose();
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsClientAsync(host).ConfigureAwait(false);
                stream = ssl;
                reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
                writer = new StreamWriter(stream, Encoding.ASCII, 4096, leaveOpen: true)
                {
                    NewLine = "\r\n",
                    AutoFlush = true,
                };
                await CommandAsync(reader, writer, $"EHLO {hostname}", "250").ConfigureAwait(false);
            }

            if (username.Length > 0)
                await AuthenticateAsync(reader, writer, username, password).ConfigureAwait(false);

            await CommandAsync(reader, writer, $"MAIL FROM:<{from}>", "250").ConfigureAwait(false);
            await CommandAsync(reader, writer, $"RCPT TO:<{to}>", "250").ConfigureAwait(false);
            await CommandAsync(reader, writer, "DATA", "354").ConfigureAwait(false);

            var message = BuildMessage(from, to, subject, body);
            await writer.WriteAsync(message).ConfigureAwait(false);
            await writer.WriteAsync("\r\n.\r\n").ConfigureAwait(false);
            await ExpectAsync(reader, "250").ConfigureAwait(false);

            try
            {
                await CommandAsync(reader, writer, "QUIT", "221").ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
        }
        finally
        {
            reader.Dispose();
            writer.Dispose();
        }
    }

    private static string BuildMessage(string from, string to, string subject, string body)
    {
        var builder = new StringBuilder();
        builder.Append("From: ").Append(from).Append("\r\n");
        builder.Append("To: ").Append(to).Append("\r\n");
        builder.Append("Subject: ").Append(subject).Append("\r\n");
        builder.Append("Date: ").Append(DateTime.Now.ToString("r")).Append("\r\n");
        builder.Append("MIME-Version: 1.0\r\n");
        builder.Append("Content-Type: text/plain; charset=utf-8\r\n");
        builder.Append("Content-Transfer-Encoding: 8bit\r\n\r\n");
        builder.Append(body.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        // Dot-stuffing: a line consisting of a single dot would end DATA early.
        return builder.ToString().Replace("\r\n.", "\r\n..");
    }

    private static async Task AuthenticateAsync(
        StreamReader reader, StreamWriter writer, string username, string password)
    {
        await CommandAsync(reader, writer, "AUTH LOGIN", "334").ConfigureAwait(false);
        await CommandAsync(reader, writer, Convert.ToBase64String(Encoding.UTF8.GetBytes(username)), "334")
            .ConfigureAwait(false);
        await CommandAsync(reader, writer, Convert.ToBase64String(Encoding.UTF8.GetBytes(password)), "235")
            .ConfigureAwait(false);
    }

    private static async Task CommandAsync(
        StreamReader reader, StreamWriter writer, string command, string expected)
    {
        await writer.WriteAsync(command + "\r\n").ConfigureAwait(false);
        await ExpectAsync(reader, expected).ConfigureAwait(false);
    }

    private static async Task ExpectAsync(StreamReader reader, string expected)
    {
        string? line;
        do
        {
            line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
                throw new IOException("The SMTP server closed the connection.");
        }
        while (line.Length > 3 && line[3] == '-');

        if (!line.StartsWith(expected, StringComparison.Ordinal))
            throw new IOException($"SMTP said: {line}");
    }
}
