using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Masloohak.Core.Entities
{
    // Table to store user's bookmarked or favorite products
    public class UserFavorite
    {
        [Key]
        public long FavoriteId { get; set; }

        [Required]
        public string UserId { get; set; }

        public int ProductId { get; set; }

        public DateTime BookmarkedAt { get; set; } = DateTime.UtcNow;

        // Navigation property to Product
        [ForeignKey("ProductId")]
        public virtual Product Product { get; set; }
    }
}