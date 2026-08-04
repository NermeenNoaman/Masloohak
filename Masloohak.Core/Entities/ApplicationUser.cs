using Microsoft.AspNetCore.Identity;

namespace Masloohak.Core.Entities
{
    // NEW FILE
    // Extends the default IdentityUser to add application-specific fields.
    // Reason: IdentityUser.UserName MUST be unique. The previous code stored the
    // user's FullName directly in UserName, which will eventually collide
    // (two people can easily share the same name) and cause Register() to fail
    // unpredictably. FullName is now stored in its own column instead, and
    // UserName/Email are used as the unique identifiers.
    public class ApplicationUser : IdentityUser
    {
        // Full display name of the user (e.g. "Ahmed Ali").
        // Not used for login, not required to be unique.
        public string FullName { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;
    }
}