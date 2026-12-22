using System.Net;
using System.Net.Mail;

namespace MainApi.Services;

public sealed record EmailSendResult(bool Succeeded, bool SmtpConfigured, string Message);

public interface IPortalEmailService
{
    bool IsSmtpConfigured();
    Task<EmailSendResult> SendWelcomeEmailAsync(string toEmail, string username, CancellationToken ct = default);
    Task<EmailSendResult> SendEmailAsync(string toEmail, string subject, string body, CancellationToken ct = default);
}

public sealed class PortalEmailService : IPortalEmailService
{
    private readonly IPortalAdminSettingsService _settings;
    private readonly ILogger<PortalEmailService> _logger;

    public PortalEmailService(IPortalAdminSettingsService settings, ILogger<PortalEmailService> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    private (string Host, int Port, string User, string Pass, bool UseSsl, string FromEmail, string FromName) ResolveSmtp()
    {
        var cfg = _settings.GetCurrent().Email;
        var host = !string.IsNullOrWhiteSpace(cfg.SmtpHost)
            ? cfg.SmtpHost.Trim()
            : (Environment.GetEnvironmentVariable("SMTP_HOST") ?? string.Empty).Trim();
        var port = cfg.SmtpPort > 0
            ? cfg.SmtpPort
            : int.TryParse(Environment.GetEnvironmentVariable("SMTP_PORT"), out var ep) ? ep : 587;
        var user = !string.IsNullOrWhiteSpace(cfg.SmtpUser)
            ? cfg.SmtpUser.Trim()
            : (Environment.GetEnvironmentVariable("SMTP_USER") ?? string.Empty).Trim();
        var pass = !string.IsNullOrWhiteSpace(cfg.SmtpPassword)
            ? cfg.SmtpPassword
            : (Environment.GetEnvironmentVariable("SMTP_PASS") ?? string.Empty);
        var from = string.IsNullOrWhiteSpace(cfg.ContactEmail) ? "contact@myimgtools.net" : cfg.ContactEmail.Trim();
        var name = string.IsNullOrWhiteSpace(cfg.SenderName) ? "MyImgTools" : cfg.SenderName.Trim();
        return (host, port, user, pass, cfg.SmtpUseSsl, from, name);
    }

    public bool IsSmtpConfigured()
    {
        var smtp = ResolveSmtp();
        return !string.IsNullOrWhiteSpace(smtp.Host);
    }

    public async Task<EmailSendResult> SendWelcomeEmailAsync(string toEmail, string username, CancellationToken ct = default)
    {
        var cfg = _settings.GetCurrent().Email;
        if (!cfg.AutoSendWelcomeEmail)
            return new EmailSendResult(false, IsSmtpConfigured(), "Envio automático de boas-vindas desativado.");

        var body = (cfg.WelcomeBody ?? string.Empty)
            .Replace("{{username}}", username)
            .Replace("{{contactEmail}}", cfg.ContactEmail ?? "contact@myimgtools.net");
        return await SendEmailAsync(toEmail, cfg.WelcomeSubject, body, ct);
    }

    public async Task<EmailSendResult> SendEmailAsync(string toEmail, string subject, string body, CancellationToken ct = default)
    {
        var smtp = ResolveSmtp();
        if (string.IsNullOrWhiteSpace(smtp.Host))
        {
            _logger.LogInformation("SMTP não configurado. E-mail simulado para {To}: {Subject}", toEmail, subject);
            return new EmailSendResult(false, false, "Configure o servidor SMTP na aba Configurações (ou via SMTP_HOST/SMTP_USER/SMTP_PASS no .env) para disparar e-mails reais.");
        }

        try
        {
            using var msg = new MailMessage
            {
                From = new MailAddress(smtp.FromEmail, smtp.FromName),
                Subject = subject,
                Body = body,
                IsBodyHtml = false
            };
            msg.To.Add(toEmail.Trim());

            using var client = new SmtpClient(smtp.Host, smtp.Port)
            {
                EnableSsl = smtp.UseSsl,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 15000
            };
            if (!string.IsNullOrWhiteSpace(smtp.User))
            {
                client.Credentials = new NetworkCredential(smtp.User, smtp.Pass);
            }

            await client.SendMailAsync(msg, ct);
            return new EmailSendResult(true, true, "E-mail enviado com sucesso.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao enviar e-mail para {To}", toEmail);
            return new EmailSendResult(false, true, $"Falha SMTP: {ex.Message}");
        }
    }
}
