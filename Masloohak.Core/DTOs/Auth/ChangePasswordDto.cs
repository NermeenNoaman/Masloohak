using System.ComponentModel.DataAnnotations;

namespace Masloohak.API.DTOs.Auth
{
    // DTO for handling password modification requests from an authenticated user.
    //
    // CHANGED:
    //  - Removed "Email" field. SECURITY REASON: the endpoint identifies the target user
    //    strictly from the JWT (ClaimTypes.NameIdentifier), so a logged-in user can never
    //    pass someone else's email in the body and change a different account's password.
    //  - Added "ConfirmNewPassword" as requested, validated against NewPassword via [Compare].
    public class ChangePasswordDto
    {
        [Required]
        public string CurrentPassword { get; set; } = string.Empty;

        [Required]
        [StringLength(100, MinimumLength = 6)]
        public string NewPassword { get; set; } = string.Empty;

        [Required]
        [Compare(nameof(NewPassword), ErrorMessage = "The new password and confirmation password do not match.")]
        public string ConfirmNewPassword { get; set; } = string.Empty;
    }
}