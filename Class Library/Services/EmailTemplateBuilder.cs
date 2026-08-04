using Masloohak.Core.Interfaces;

namespace Masloohak.Infrastructure.Services
{
    public class EmailTemplateBuilder : IEmailTemplateBuilder
    {
        public string BuildPriceAlertEmail(string productName, decimal currentPrice, decimal targetPrice, string productUrl)
        {
            return $@"
<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8'>
    <style>
        body {{ font-family: Arial, sans-serif; background-color: #f4f4f4; margin: 0; padding: 0; }}
        .container {{ max-width: 600px; margin: 20px auto; background: #ffffff; padding: 30px; border-radius: 8px; box-shadow: 0 2px 4px rgba(0,0,0,0.1); }}
        .header {{ font-size: 24px; color: #2c3e50; font-weight: bold; margin-bottom: 20px; text-align: center; }}
        .content {{ font-size: 16px; color: #34495e; line-height: 1.6; margin-bottom: 30px; }}
        .highlight {{ color: #e74c3c; font-weight: bold; }}
        .price-box {{ background: #f8f9fa; padding: 15px; border-radius: 6px; margin: 20px 0; text-align: center; }}
        .btn {{ display: inline-block; background: #3498db; color: #ffffff; padding: 12px 25px; text-decoration: none; border-radius: 4px; font-weight: bold; text-align: center; }}
        .footer {{ font-size: 12px; color: #95a5a6; text-align: center; margin-top: 30px; border-top: 1px solid #ecf0f1; padding-top: 15px; }}
    </style>
</head>
<body>
    <div class='container'>
        <div class='header'>Price Alert - Masloohak</div>
        <div class='content'>
            <p>Hello,</p>
            <p>Good news! The product you were monitoring has reached your desired price.</p>
            <div class='price-box'>
                <p><strong>Product:</strong> {productName}</p>
                <p><strong>Current Price:</strong> <span class='highlight'>{currentPrice} SAR</span></p>
                <p><strong>Target Price:</strong> {targetPrice} SAR</p>
            </div>
            <p style='text-align: center;'>
                <a href='{productUrl}' class='btn' target='_blank'>View Product</a>
            </p>
        </div>
        <div class='footer'>
            &copy; 2026 Masloohak Platform. All rights reserved.
        </div>
    </div>
</body>
</html>";
        }
    }
}