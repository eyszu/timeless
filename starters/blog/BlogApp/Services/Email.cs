using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Threading.Channels;

namespace BlogApp;

public sealed record EmailMessage(string To, string Subject, string Text, string Html);

public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken ct = default);
}

/// <summary>Prints the email to the console. This is the default, so you can develop without a mail server.</summary>
public sealed class ConsoleEmailSender : IEmailSender
{
    public Task SendAsync(EmailMessage m, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[email] to={m.To} subject=\"{m.Subject}\"");
        sb.AppendLine("┌──────────────── EMAIL (console, not sent) ────────────────");
        sb.AppendLine($"│ To:      {m.To}");
        sb.AppendLine($"│ Subject: {m.Subject}");
        sb.AppendLine("│");
        foreach (string line in m.Text.Split('\n'))
        {
            sb.AppendLine("│ " + line.TrimEnd('\r'));
        }

        sb.AppendLine("└────────────────────────────────────────────────────────────");
        Console.Out.Write(sb.ToString());
        return Task.CompletedTask;
    }
}

/// <summary>Sends through an SMTP server (STARTTLS when SMTP_TLS is true). Port 465 implicit TLS is not supported by SmtpClient.</summary>
public sealed class SmtpEmailSender(SmtpConfig config, string from) : IEmailSender
{
    public async Task SendAsync(EmailMessage m, CancellationToken ct = default)
    {
        using var client = new SmtpClient(config.Host, config.Port) { EnableSsl = config.UseTls, Timeout = 15_000 };
        if (config.User != null)
        {
            client.Credentials = new NetworkCredential(config.User, config.Password);
        }

        using var mail = new MailMessage { From = new MailAddress(from), Subject = m.Subject, SubjectEncoding = Encoding.UTF8, BodyEncoding = Encoding.UTF8 };
        mail.To.Add(m.To);
        mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(m.Text, Encoding.UTF8, MediaTypeNames.Text.Plain));
        mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(m.Html, Encoding.UTF8, MediaTypeNames.Text.Html));
        await client.SendMailAsync(mail, ct);
    }
}

/// <summary>
/// Sends email in the background so a slow or broken mail server never delays or fails a request.
/// Failed sends are retried, then logged. (It is in memory: use a durable outbox table if you must not lose mail on a crash.)
/// </summary>
public sealed class EmailQueue : IAsyncDisposable
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)];
    private readonly Channel<EmailMessage> _queue = Channel.CreateUnbounded<EmailMessage>();
    private readonly IEmailSender _sender;
    private readonly Task _worker;
    private readonly CancellationTokenSource _stop = new();

    public EmailQueue(IEmailSender sender)
    {
        _sender = sender;
        _worker = Task.Run(RunAsync);
    }

    public string SenderName => _sender.GetType().Name;

    public void Enqueue(EmailMessage message) => _queue.Writer.TryWrite(message);

    private async Task RunAsync()
    {
        await foreach (EmailMessage m in _queue.Reader.ReadAllAsync())
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await _sender.SendAsync(m, _stop.Token);
                    break;
                }
                catch (Exception ex) when (!_stop.IsCancellationRequested)
                {
                    if (attempt >= Backoff.Length)
                    {
                        Console.Error.WriteLine($"[email] FAILED to send \"{m.Subject}\" to {m.To} after {attempt + 1} attempts: {ex.Message}");
                        break;
                    }

                    Console.Error.WriteLine($"[email] attempt {attempt + 1} to {m.To} failed ({ex.Message}); retrying in {Backoff[attempt].TotalSeconds:0}s");
                    await Task.Delay(Backoff[attempt]);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.Complete();
        await Task.WhenAny(_worker, Task.Delay(3000));
        _stop.Cancel();
    }
}

public static class Emails
{
    public static EmailMessage Verification(string to, string name, string link, TimeSpan ttl)
    {
        string text = $"Hi {name},\n\nWelcome! Please confirm your email address by opening this link:\n\n{link}\n\nThe link works for {ttl.TotalHours:0} hours. If you did not create an account, ignore this email.\n";
        string html = $"<p>Hi {WebUtility.HtmlEncode(name)},</p><p>Welcome! Please confirm your email address:</p>" +
                      $"<p><a href=\"{WebUtility.HtmlEncode(link)}\">Verify my email</a></p>" +
                      $"<p>The link works for {ttl.TotalHours:0} hours. If you did not create an account, ignore this email.</p>";
        return new EmailMessage(to, "Verify your email address", text, html);
    }
}
