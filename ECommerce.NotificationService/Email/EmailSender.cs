using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Text;
using System.Net;

namespace ECommerce.NotificationService.Email;

public sealed class EmailSender(IOptions<EmailOptions> options) : IEmailSender
{
    private readonly EmailOptions _options = options.Value;

    public async Task SendConfirmationEmailAsync(
        string email,
        string userId,
        string token,
        CancellationToken cancellationToken = default)
    {
        var confirmationUrl =
            $"{_options.StorefrontUrl.TrimEnd('/')}/confirm-email" +
            $"?userId={Uri.EscapeDataString(userId)}" +
            $"&token={Uri.EscapeDataString(token)}";

        var link = WebUtility.HtmlEncode(confirmationUrl);

        var message = new MimeMessage();

        message.From.Add(new MailboxAddress(_options.FromName, _options.FromEmail));

        message.To.Add(MailboxAddress.Parse(email));

        message.Subject = "Confirm your email";

        message.Body = new TextPart(TextFormat.Html)
        {
            Text = $"""
                <div style="max-width: 480px; margin: 0 auto; padding: 32px 24px;
                            font-family: Arial, Helvetica, sans-serif; font-size: 16px;
                            line-height: 1.5; color: #10173D; background-color: #ffffff;">
                    <p style="margin: 0 0 32px; font-size: 20px; font-weight: bold;">Market 3</p>

                    <h1 style="margin: 0 0 12px; font-size: 24px; line-height: 1.25;">Confirm your email</h1>

                    <p style="margin: 0 0 24px;">
                        Thanks for registering. Confirm your email address to sign in to the store.
                    </p>

                    <p style="margin: 0 0 24px;">
                        <a href="{link}"
                           style="display: inline-block; padding: 12px 24px; border-radius: 6px;
                                  background-color: #1B34E0; color: #ffffff;
                                  font-weight: bold; text-decoration: none;">Confirm email</a>
                    </p>

                    <p style="margin: 0 0 4px; font-size: 14px;">
                        If the button does not work, copy this link into your browser:
                    </p>
                    <p style="margin: 0 0 32px; font-size: 14px; word-break: break-all;">{link}</p>

                    <p style="margin: 0; font-size: 14px;">
                        If you didn't create this account, you can ignore this email.
                    </p>
                </div>
                """
        };

        using var smtpClient = new SmtpClient();

        await smtpClient.ConnectAsync(
            _options.Host,
            _options.Port,
            _options.UseStartTls
                ? SecureSocketOptions.StartTls
                : SecureSocketOptions.None,
            cancellationToken);

        if (_options.UseAuthentication)
        {
            await smtpClient.AuthenticateAsync(
                _options.UserName,
                _options.Password,
                cancellationToken);
        }

        await smtpClient.SendAsync(
            message,
            cancellationToken);

        await smtpClient.DisconnectAsync(
            quit: true,
            cancellationToken);
    }
}
