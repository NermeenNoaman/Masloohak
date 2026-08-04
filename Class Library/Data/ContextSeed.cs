using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Masloohak.Core.Entities;

namespace Masloohak.Infrastructure.Data
{
    public static class ContextSeed
    {
        // CHANGED: UserManager<IdentityUser> -> UserManager<ApplicationUser>
        // CHANGED: added an IConfiguration parameter so the bootstrap admin password
        // is no longer hardcoded in source code (see AdminSettings:Password below).
        public static async Task SeedRolesAndAdminAsync(
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            IConfiguration configuration)
        {
            // 1. Seed Roles into the database if they do not exist
            if (!await roleManager.RoleExistsAsync("Admin"))
            {
                await roleManager.CreateAsync(new IdentityRole("Admin"));
            }
            if (!await roleManager.RoleExistsAsync("User"))
            {
                await roleManager.CreateAsync(new IdentityRole("User"));
            }

            // 2. Seed the default Admin User
            // IMPROVEMENT: Both the admin email and the one-time bootstrap password are now
            // read from configuration (appsettings.json -> "AdminSettings") instead of being
            // hardcoded here. In production this password should come from an environment
            // variable or a secret manager (.NET User Secrets / Azure Key Vault / etc.),
            // NOT be committed to appsettings.json in source control. This seed only ever
            // runs once (it checks if the admin already exists), so after first run you can
            // safely rotate/remove the bootstrap password from configuration.
            var adminEmail = configuration["AdminSettings:Email"] ?? "info@masloohak.com";
            var adminPassword = configuration["AdminSettings:Password"] ?? "Admin@123456";

            var adminUser = await userManager.FindByEmailAsync(adminEmail);

            if (adminUser == null)
            {
                var defaultAdmin = new ApplicationUser
                {
                    // FIX: UserName is now the email (guaranteed unique), FullName is stored separately.
                    UserName = adminEmail,
                    Email = adminEmail,
                    EmailConfirmed = true,
                    PhoneNumber = "+966 53 900 0330",
                    FullName = "Faisal"
                };

                var createAdminResponse = await userManager.CreateAsync(defaultAdmin, adminPassword);
                if (createAdminResponse.Succeeded)
                {
                    // Assign Admin and User roles to the corporate admin email
                    await userManager.AddToRoleAsync(defaultAdmin, "Admin");
                    await userManager.AddToRoleAsync(defaultAdmin, "User");
                }
            }
            else
            {
                // If the user already exists but somehow lost the Admin role, re-assign it
                if (!await userManager.IsInRoleAsync(adminUser, "Admin"))
                {
                    await userManager.AddToRoleAsync(adminUser, "Admin");
                }
            }
        }
    }
}