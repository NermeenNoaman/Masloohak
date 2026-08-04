namespace Masloohak.Core.Interfaces
{
    public interface IEmailTemplateBuilder
    {
        string BuildPriceAlertEmail(string productName, decimal currentPrice, decimal targetPrice, string productUrl);
    }
}