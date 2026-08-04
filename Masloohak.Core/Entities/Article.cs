using System;
using System.ComponentModel.DataAnnotations;

namespace Masloohak.Core.Entities
{
    public class Article
    {
        [Key]
        public int ArticleId { get; set; }

        [Required]
        public string Title { get; set; } = string.Empty;

        [Required]
        public string Slug { get; set; } = string.Empty; 

        public string? Summary { get; set; }

        [Required]
        public string Content { get; set; } = string.Empty;

        public string? CoverImageUrl { get; set; }

        public string? MetaTitle { get; set; }

        public string? MetaDescription { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public DateTime? UpdatedAt { get; set; }

        public bool IsDeleted { get; set; } = false; 
    }
}