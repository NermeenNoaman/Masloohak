namespace Masloohak.Core.Configuration
{
    public class EmailSettings
    {
        public string Server { get; set; } = string.Empty;
        public int Port { get; set; } = 587;
        public string FromEmail { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;

        // New configuration options for flexible Zoho SSL / STARTTLS connectivity
        public bool UseSSL { get; set; } = false;
        public bool UseStartTls { get; set; } = true;
    }
}