using MailKit.Net.Smtp;
using MailKit.Security;
using Masloohak.Core.Configuration;
using Masloohak.Core.Interfaces;
using Microsoft.Extensions.Options;
using MimeKit;
using System.Net.Mail;
using System.Threading.Tasks;
using SmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace Masloohak.Infrastructure.Services
{
    public class EmailService : IEmailService
    {
        private readonly EmailSettings _emailSettings;

        public EmailService(IOptions<EmailSettings> emailSettings)
        {
            _emailSettings = emailSettings.Value;
        }

        public async Task SendEmailAsync(string to, string subject, string htmlBody)
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(_emailSettings.DisplayName, _emailSettings.FromEmail));
            message.To.Add(MailboxAddress.Parse(to));
            message.Subject = subject;

            var builder = new BodyBuilder
            {
                HtmlBody = htmlBody
            };
            message.Body = builder.ToMessageBody();

            using var client = new SmtpClient();

            // Determine secure socket options based on appsettings configuration for Zoho or others
            SecureSocketOptions socketOptions = SecureSocketOptions.Auto;
            if (_emailSettings.UseSSL)
            {
                socketOptions = SecureSocketOptions.SslOnConnect;
            }
            else if (_emailSettings.UseStartTls)
            {
                socketOptions = SecureSocketOptions.StartTls;
            }

            await client.ConnectAsync(_emailSettings.Server, _emailSettings.Port, socketOptions);
            await client.AuthenticateAsync(_emailSettings.Username, _emailSettings.Password);
            await client.SendAsync(message);
            await client.DisconnectAsync(true);
        }
    }
}