using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Masloohak.Core.Entities
{
    // Table to store price drop alert requests from registered users
    public class PriceAlert
    {
        [Key]
        public long AlertId { get; set; }

        [Required]
        public string UserId { get; set; }

        public int ProductId { get; set; }

        public decimal TargetPrice { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public bool IsTriggered { get; set; } = false;

        // Navigation property to Product
        [ForeignKey("ProductId")]
        public virtual Product Product { get; set; }
    }
}