using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Text.Json;

namespace MainApi.Services;

public sealed record EmailSendResult(bool Succeeded, bool SmtpConfigured, string Message);

public interface IPortalEmailService
{
    bool IsSmtpConfigured();
    Task<EmailSendResult> SendWelcomeEmailAsync(string toEmail, string username, string? locale = null, CancellationToken ct = default);
    Task<EmailSendResult> SendEmailAsync(string toEmail, string subject, string body, CancellationToken ct = default, string? fromEmailOverride = null, string? locale = null);
}

public sealed class PortalEmailService : IPortalEmailService
{
    private readonly IPortalAdminSettingsService _settings;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<PortalEmailService> _logger;

    public PortalEmailService(
        IPortalAdminSettingsService settings,
        IHttpClientFactory httpClientFactory,
        ILogger<PortalEmailService> logger)
    {
        _settings = settings;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private (string Provider, string Host, int Port, string User, string Pass, bool UseSsl, string ReplyTo, string FromName, string CfAccountId, string CfToken, string CfWorkerUrl, string CfWorkerSecret, string ResendApiKey) ResolveConfig()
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

        var cfAccountId = !string.IsNullOrWhiteSpace(cfg.CloudflareAccountId)
            ? cfg.CloudflareAccountId.Trim()
            : (Environment.GetEnvironmentVariable("CLOUDFLARE_ACCOUNT_ID") ?? string.Empty).Trim();
        var cfToken = !string.IsNullOrWhiteSpace(cfg.CloudflareEmailApiToken)
            ? cfg.CloudflareEmailApiToken.Trim()
            : (Environment.GetEnvironmentVariable("CLOUDFLARE_EMAIL_API_TOKEN") ?? string.Empty).Trim();

        var cfWorkerUrl = (Environment.GetEnvironmentVariable("CLOUDFLARE_EMAIL_WORKER_URL") ?? string.Empty).Trim();
        var cfWorkerSecret = (Environment.GetEnvironmentVariable("CLOUDFLARE_EMAIL_WORKER_SECRET") ?? string.Empty).Trim();

        var resendApiKey = !string.IsNullOrWhiteSpace(pass) && host.Contains("resend", StringComparison.OrdinalIgnoreCase)
            ? pass.Trim()
            : (Environment.GetEnvironmentVariable("RESEND_API_KEY") ?? string.Empty).Trim();

        var replyTo = string.IsNullOrWhiteSpace(cfg.ContactEmail) ? "hello@myimgtools.net" : cfg.ContactEmail.Trim();
        var name = string.IsNullOrWhiteSpace(cfg.SenderName) ? "MyImgTools" : cfg.SenderName.Trim();

        var hasResend = !string.IsNullOrWhiteSpace(resendApiKey);
        var hasWorker = !string.IsNullOrWhiteSpace(cfWorkerUrl) && !string.IsNullOrWhiteSpace(cfWorkerSecret);
        var hasSmtp = !string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(pass) && !host.Contains("resend", StringComparison.OrdinalIgnoreCase);

        string provider;
        if (hasResend)
            provider = "resend";
        else if (string.Equals(cfg.DeliveryProvider, "cloudflare", StringComparison.OrdinalIgnoreCase))
            provider = "cloudflare";
        else if (!hasSmtp && hasWorker)
            provider = "cloudflare";
        else
            provider = "smtp";

        return (provider, host, port, user, pass, cfg.SmtpUseSsl, replyTo, name, cfAccountId, cfToken, cfWorkerUrl, cfWorkerSecret, resendApiKey);
    }

    public bool IsSmtpConfigured()
    {
        var c = ResolveConfig();
        if (c.Provider == "resend")
            return !string.IsNullOrWhiteSpace(c.ResendApiKey);
        if (c.Provider == "cloudflare")
            return (!string.IsNullOrWhiteSpace(c.CfWorkerUrl) && !string.IsNullOrWhiteSpace(c.CfWorkerSecret))
                || (!string.IsNullOrWhiteSpace(c.CfAccountId) && !string.IsNullOrWhiteSpace(c.CfToken));
        return !string.IsNullOrWhiteSpace(c.Host) && !string.IsNullOrWhiteSpace(c.Pass);
    }

    public async Task<EmailSendResult> SendWelcomeEmailAsync(string toEmail, string username, string? locale = null, CancellationToken ct = default)
    {
        var cfg = _settings.GetCurrent().Email;
        if (!cfg.AutoSendWelcomeEmail)
            return new EmailSendResult(false, IsSmtpConfigured(), "Envio automático de boas-vindas desativado.");

        var replyTo = string.IsNullOrWhiteSpace(cfg.ContactEmail) ? "hello@myimgtools.net" : cfg.ContactEmail.Trim();
        var welcomeFrom = string.IsNullOrWhiteSpace(cfg.WelcomeFromEmail) ? replyTo : cfg.WelcomeFromEmail.Trim();
        var (tplSubject, tplBody, normLocale) = cfg.GetWelcomeTemplate(locale);
        var subject = (tplSubject ?? string.Empty)
            .Replace("{{username}}", username)
            .Replace("{{contactEmail}}", replyTo);
        var body = (tplBody ?? string.Empty)
            .Replace("{{username}}", username)
            .Replace("{{contactEmail}}", replyTo);

        return await SendEmailAsync(toEmail, subject, body, ct, fromEmailOverride: welcomeFrom, locale: normLocale);
    }

    public async Task<EmailSendResult> SendEmailAsync(
        string toEmail,
        string subject,
        string body,
        CancellationToken ct = default,
        string? fromEmailOverride = null,
        string? locale = null)
    {
        var c = ResolveConfig();
        var htmlBody = BuildBrandedHtml(subject, body, c.ReplyTo, locale);

        if (c.Provider == "resend")
        {
            var fromAddr = string.IsNullOrWhiteSpace(fromEmailOverride) ? c.ReplyTo : fromEmailOverride.Trim();
            try
            {
                var client = _httpClientFactory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(20);
                var unsubUrl = PortalEmailConfig.NormalizeLocale(locale) switch
                {
                    "pt-BR" => "https://myimgtools.net/ptbr/conta",
                    "es-419" => "https://myimgtools.net/esp/cuenta",
                    _ => "https://myimgtools.net/eng/account"
                };

                var resendPayload = JsonSerializer.Serialize(new
                {
                    from = $"{c.FromName} <{fromAddr}>",
                    to = new[] { toEmail.Trim() },
                    reply_to = c.ReplyTo,
                    subject,
                    text = body,
                    html = htmlBody,
                    headers = new Dictionary<string, string>
                    {
                        ["List-Unsubscribe"] = $"<mailto:{c.ReplyTo}?subject=unsubscribe>, <{unsubUrl}>",
                        ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click",
                        ["X-Entity-Ref-ID"] = Guid.NewGuid().ToString("N")
                    }
                });

                using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
                {
                    Content = new StringContent(resendPayload, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.ResendApiKey);

                using var resp = await client.SendAsync(req, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Resend API erro HTTP {Status} para {To}: {Body}", (int)resp.StatusCode, toEmail, raw);
                    return new EmailSendResult(false, true, $"Resend retornou erro HTTP {(int)resp.StatusCode}: {raw}");
                }

                _logger.LogInformation("E-mail enviado via Resend ({From}) para {To}: {Subject}", fromAddr, toEmail, subject);
                return new EmailSendResult(true, true, $"E-mail enviado via Resend ({fromAddr}) com sucesso!");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao enviar e-mail via Resend para {To}", toEmail);
                return new EmailSendResult(false, true, $"Falha Resend: {ex.Message}");
            }
        }

        if (c.Provider == "cloudflare")
        {
            var fromAddr = string.IsNullOrWhiteSpace(fromEmailOverride) ? c.ReplyTo : fromEmailOverride.Trim();

            // 1. Preferencial: Cloudflare Email Worker dedicado (binding nativo env.EMAIL.send)
            if (!string.IsNullOrWhiteSpace(c.CfWorkerUrl) && !string.IsNullOrWhiteSpace(c.CfWorkerSecret))
            {
                try
                {
                    var client = _httpClientFactory.CreateClient();
                    client.Timeout = TimeSpan.FromSeconds(20);
                    var workerPayload = JsonSerializer.Serialize(new
                    {
                        to = toEmail.Trim(),
                        fromEmail = fromAddr,
                        fromName = c.FromName,
                        replyTo = c.ReplyTo,
                        subject,
                        text = body,
                        html = htmlBody
                    });

                    using var req = new HttpRequestMessage(HttpMethod.Post, c.CfWorkerUrl)
                    {
                        Content = new StringContent(workerPayload, Encoding.UTF8, "application/json")
                    };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.CfWorkerSecret);

                    using var resp = await client.SendAsync(req, ct);
                    var raw = await resp.Content.ReadAsStringAsync(ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        _logger.LogWarning("Cloudflare Email Worker erro HTTP {Status} para {To}: {Body}", (int)resp.StatusCode, toEmail, raw);
                        return new EmailSendResult(false, true, $"Cloudflare Email Worker erro HTTP {(int)resp.StatusCode}: {raw}");
                    }

                    _logger.LogInformation("E-mail enviado via Cloudflare Email Worker ({From}) para {To}: {Subject}", fromAddr, toEmail, subject);
                    return new EmailSendResult(true, true, $"E-mail enviado via Cloudflare Email Worker ({fromAddr}) com sucesso!");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Falha ao enviar e-mail via Cloudflare Email Worker para {To}", toEmail);
                    return new EmailSendResult(false, true, $"Falha Cloudflare Email Worker: {ex.Message}");
                }
            }

            // 2. Alternativa: Cloudflare Email Sending REST API (Account ID + API Token)
            if (string.IsNullOrWhiteSpace(c.CfAccountId) || string.IsNullOrWhiteSpace(c.CfToken))
            {
                return new EmailSendResult(
                    false,
                    false,
                    "Configure o Cloudflare Email Worker ou o Account ID + API Token de Email Sending na aba Configurações para disparar via Cloudflare.");
            }

            try
            {
                var client = _httpClientFactory.CreateClient();
                var url = $"https://api.cloudflare.com/client/v4/accounts/{Uri.EscapeDataString(c.CfAccountId)}/email/sending/send";
                var payload = JsonSerializer.Serialize(new
                {
                    to = toEmail.Trim(),
                    from = new { address = fromAddr, name = c.FromName },
                    reply_to = c.ReplyTo,
                    subject,
                    text = body,
                    html = htmlBody
                });

                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.CfToken);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                using var resp = await client.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    var errBody = await resp.Content.ReadAsStringAsync(cts.Token);
                    _logger.LogWarning("Cloudflare Email Sending HTTP {Status}: {Body}", (int)resp.StatusCode, errBody);
                    return new EmailSendResult(false, true, $"Cloudflare Email Sending retornou HTTP {(int)resp.StatusCode}. Verifique se o domínio está habilitado em Email Sending.");
                }

                return new EmailSendResult(true, true, $"E-mail enviado via Cloudflare ({fromAddr}) com sucesso!");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao enviar e-mail via Cloudflare para {To}", toEmail);
                return new EmailSendResult(false, true, $"Falha Cloudflare Email: {ex.Message}");
            }
        }

        // Modo SMTP Direto (Outlook / Brevo / Resend / Gmail)
        if (string.IsNullOrWhiteSpace(c.Host) || string.IsNullOrWhiteSpace(c.Pass))
        {
            _logger.LogInformation("SMTP sem senha/host configurado. E-mail simulado para {To}: {Subject}", toEmail, subject);
            return new EmailSendResult(
                false,
                false,
                "Preencha a Senha SMTP (ou Senha de Aplicativo do Outlook / chave SMTP do Brevo/Resend) em Configurações → E-mails & Campanhas.");
        }

        try
        {
            // No Outlook/Office365, o endereço From precisa coincidir com a conta autenticada (ex: rodrigomyimgtools@outlook.com),
            // enquanto Reply-To aponta para hello@myimgtools.net (que volta ao Outlook pelo Cloudflare Email Routing).
            var isOutlookHost = c.Host.Contains("outlook", StringComparison.OrdinalIgnoreCase)
                || c.Host.Contains("office365", StringComparison.OrdinalIgnoreCase)
                || c.Host.Contains("hotmail", StringComparison.OrdinalIgnoreCase);

            var fromAddr = isOutlookHost && !string.IsNullOrWhiteSpace(c.User)
                ? c.User
                : (!string.IsNullOrWhiteSpace(fromEmailOverride) ? fromEmailOverride.Trim() : c.ReplyTo);

            using var msg = new MailMessage
            {
                From = new MailAddress(fromAddr, c.FromName),
                Subject = subject,
                Body = body,
                IsBodyHtml = false,
                BodyEncoding = Encoding.UTF8,
                SubjectEncoding = Encoding.UTF8
            };
            msg.To.Add(toEmail.Trim());
            msg.ReplyToList.Add(new MailAddress(c.ReplyTo, c.FromName));
            msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(body, Encoding.UTF8, MediaTypeNames.Text.Plain));
            msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(htmlBody, Encoding.UTF8, MediaTypeNames.Text.Html));

            using var client = new SmtpClient(c.Host, c.Port)
            {
                EnableSsl = c.UseSsl,
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 15000
            };
            if (!string.IsNullOrWhiteSpace(c.User))
            {
                client.Credentials = new NetworkCredential(c.User, c.Pass);
            }

            await client.SendMailAsync(msg, ct);
            return new EmailSendResult(true, true, $"E-mail enviado com sucesso (Reply-To: {c.ReplyTo})!");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao enviar e-mail SMTP para {To}", toEmail);
            return new EmailSendResult(false, true, $"Falha SMTP: {ex.Message}");
        }
    }

    private static string BuildBrandedHtml(string subject, string plainBody, string replyTo, string? locale = null)
    {
        var norm = PortalEmailConfig.NormalizeLocale(locale);
        var (ctaLabel, ctaUrl, accountUrl, supportPrefix, reasonText, unsubLabel, htmlLang) = norm switch
        {
            "pt-BR" => (
                "Acessar MyImgTools",
                "https://myimgtools.net/ptbr",
                "https://myimgtools.net/ptbr/conta",
                "Dúvidas ou suporte:",
                "Você recebeu este e-mail porque possui uma conta ativa em MyImgTools.",
                "Gerenciar preferências",
                "pt-BR"),
            "es-419" => (
                "Abrir MyImgTools",
                "https://myimgtools.net/esp",
                "https://myimgtools.net/esp/cuenta",
                "¿Dudas o soporte?",
                "Recibiste este correo porque tienes una cuenta activa en MyImgTools.",
                "Gestionar preferencias",
                "es"),
            _ => (
                "Open MyImgTools",
                "https://myimgtools.net/eng",
                "https://myimgtools.net/eng/account",
                "Questions or support:",
                "You received this email because you have an active account on MyImgTools.",
                "Manage preferences",
                "en")
        };

        var safeSubject = WebUtility.HtmlEncode(subject ?? "MyImgTools");
        var safeReplyTo = WebUtility.HtmlEncode(replyTo ?? "hello@myimgtools.net");
        var paragraphs = (plainBody ?? string.Empty)
            .Replace("\r\n", "\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(p => $"<p style=\"margin:0 0 14px 0; line-height:1.6; color:#334155;\">{WebUtility.HtmlEncode(p).Replace("\n", "<br/>")}</p>");

        return $"""
            <!DOCTYPE html>
            <html lang="{htmlLang}">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width,initial-scale=1" />
              <title>{safeSubject}</title>
            </head>
            <body style="margin:0;padding:24px;background:#f8fafc;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Arial,sans-serif;color:#1e293b;">
              <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:580px;margin:0 auto;background:#ffffff;border-radius:12px;border:1px solid #e2e8f0;overflow:hidden;">
                <tr>
                  <td style="background:#4f46e5;padding:20px 26px;color:#ffffff;">
                    <div style="font-size:18px;font-weight:700;letter-spacing:-0.01em;">MyImgTools</div>
                    <div style="font-size:13px;opacity:0.92;margin-top:4px;">{safeSubject}</div>
                  </td>
                </tr>
                <tr>
                  <td style="padding:26px;font-size:15px;">
                    {string.Join("\n", paragraphs)}
                    <div style="margin-top:22px;">
                      <a href="{ctaUrl}" style="display:inline-block;background:#4f46e5;color:#ffffff;text-decoration:none;font-weight:600;padding:11px 22px;border-radius:8px;font-size:14px;">
                        {ctaLabel}
                      </a>
                    </div>
                  </td>
                </tr>
                <tr>
                  <td style="background:#f8fafc;padding:16px 26px;border-top:1px solid #e2e8f0;font-size:12px;line-height:1.5;color:#64748b;">
                    <div>{reasonText}</div>
                    <div style="margin-top:6px;">
                      {supportPrefix} <a href="mailto:{safeReplyTo}" style="color:#4f46e5;text-decoration:none;">{safeReplyTo}</a>
                      &nbsp;·&nbsp;
                      <a href="{accountUrl}" style="color:#4f46e5;text-decoration:none;">{unsubLabel}</a>
                    </div>
                  </td>
                </tr>
              </table>
            </body>
            </html>
            """;
    }
}
