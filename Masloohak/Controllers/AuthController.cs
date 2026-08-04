using Masloohak.API.DTOs.Auth;
using Masloohak.Core.DTOs;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Masloohak.API.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AuthController : ControllerBase
    {
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly RoleManager<IdentityRole> _roleManager;
        private readonly IAuthRepository _authRepository;
        private readonly IConfiguration _configuration;
        private readonly IEmailService _emailService;
        private readonly ILogger<AuthController> _logger;

        public AuthController(
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            IAuthRepository authRepository,
            IConfiguration configuration,
            IEmailService emailService,
            ILogger<AuthController> logger)
        {
            _userManager = userManager;
            _roleManager = roleManager;
            _authRepository = authRepository;
            _configuration = configuration;
            _emailService = emailService;
            _logger = logger;
        }

        [HttpPost("register")]
        public async Task<IActionResult> Register([FromBody] RegisterDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var userExists = await _userManager.FindByEmailAsync(model.Email);
            if (userExists != null)
                return BadRequest(new AuthResponseDto { IsAuthenticated = false, Message = "Email is already registered!" });

            var user = new ApplicationUser
            {
                UserName = model.Email,
                Email = model.Email,
                PhoneNumber = model.Phone,
                FullName = model.FullName
            };

            var result = await _userManager.CreateAsync(user, model.Password);
            if (!result.Succeeded)
            {
                var errors = string.Join(", ", result.Errors.Select(e => e.Description));
                return BadRequest(new AuthResponseDto { IsAuthenticated = false, Message = errors });
            }

            if (!await _roleManager.RoleExistsAsync("User"))
                await _roleManager.CreateAsync(new IdentityRole("User"));

            await _userManager.AddToRoleAsync(user, "User");

            return Ok(new AuthResponseDto { IsAuthenticated = true, Message = "User registered successfully!" });
        }

        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var user = await _userManager.FindByEmailAsync(model.Email);
            if (user == null || !await _userManager.CheckPasswordAsync(user, model.Password))
                return Unauthorized(new AuthResponseDto { IsAuthenticated = false, Message = "Invalid email or password!" });

            if (!user.IsActive)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new AuthResponseDto
                {
                    IsAuthenticated = false,
                    Message = "Your account has been deactivated. Please contact support."
                });
            }

            var tokenString = await GenerateJwtTokenAsync(user);
            var refreshTokenString = GenerateSecureRefreshToken();

            var refreshTokenEntity = new RefreshToken
            {
                Token = refreshTokenString,
                UserId = user.Id,
                ExpiresAt = DateTime.UtcNow.AddDays(7),
                IsUsed = false,
                IsRevoked = false
            };
            await _authRepository.SaveRefreshTokenAsync(refreshTokenEntity);

            return Ok(new AuthResponseDto
            {
                IsAuthenticated = true,
                Message = "Logged in successfully!",
                Token = tokenString,
                RefreshToken = refreshTokenString,
                TokenExpiration = DateTime.UtcNow.AddHours(1)
            });
        }

        [HttpPost("refresh-token")]
        public async Task<IActionResult> RefreshToken([FromBody] TokenRequestDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var storedToken = await _authRepository.GetRefreshTokenAsync(model.RefreshToken);
            if (storedToken == null)
                return BadRequest(new AuthResponseDto { IsAuthenticated = false, Message = "Invalid or expired refresh token!" });

            if (storedToken.IsUsed)
            {
                await _authRepository.RevokeAllUserTokensAsync(storedToken.UserId);
                return BadRequest(new AuthResponseDto
                {
                    IsAuthenticated = false,
                    Message = "Refresh token reuse detected. All sessions have been revoked for security. Please log in again."
                });
            }

            if (!storedToken.IsActive)
                return BadRequest(new AuthResponseDto { IsAuthenticated = false, Message = "Invalid or expired refresh token!" });

            var user = await _userManager.FindByIdAsync(storedToken.UserId);
            if (user == null)
                return BadRequest(new AuthResponseDto { IsAuthenticated = false, Message = "User not found!" });

            storedToken.IsUsed = true;
            await _authRepository.SaveRefreshTokenAsync(storedToken);

            var newAccessToken = await GenerateJwtTokenAsync(user);
            var newRefreshToken = GenerateSecureRefreshToken();

            var newRefreshTokenEntity = new RefreshToken
            {
                Token = newRefreshToken,
                UserId = user.Id,
                ExpiresAt = DateTime.UtcNow.AddDays(7),
                IsUsed = false,
                IsRevoked = false
            };
            await _authRepository.SaveRefreshTokenAsync(newRefreshTokenEntity);

            return Ok(new AuthResponseDto
            {
                IsAuthenticated = true,
                Message = "Token refreshed successfully!",
                Token = newAccessToken,
                RefreshToken = newRefreshToken,
                TokenExpiration = DateTime.UtcNow.AddHours(1)
            });
        }

        [HttpPost("logout")]
        public async Task<IActionResult> Logout([FromBody] TokenRequestDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            await _authRepository.RevokeRefreshTokenAsync(model.RefreshToken);
            return Ok(new { Message = "Logged out successfully! Session revoked." });
        }

        [HttpPost("change-password")]
        [Authorize]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new AuthResponseDto { IsAuthenticated = false, Message = "Invalid session." });

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return NotFound(new AuthResponseDto { IsAuthenticated = false, Message = "User not found." });

            var result = await _userManager.ChangePasswordAsync(user, model.CurrentPassword, model.NewPassword);
            if (!result.Succeeded)
            {
                var errors = string.Join(", ", result.Errors.Select(e => e.Description));
                return BadRequest(new AuthResponseDto { IsAuthenticated = false, Message = errors });
            }

            await _authRepository.RevokeAllUserTokensAsync(user.Id);

            return Ok(new AuthResponseDto { IsAuthenticated = true, Message = "Password changed successfully." });
        }

        // =========================================================================
        // FORGOT PASSWORD (Step 1 - Generate token and send email via IEmailService)
        // =========================================================================
        [HttpPost("forgot-password")]
        public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var user = await _userManager.FindByEmailAsync(model.Email);

            // SECURITY: Return generic success message to prevent user enumeration
            if (user == null)
            {
                _logger.LogWarning("Password reset requested for non-existent email: {Email}", model.Email);
                return Ok(new { Message = "If this email is registered, a password reset link has been sent." });
            }

            try
            {
                var rawToken = await _userManager.GeneratePasswordResetTokenAsync(user);
                var encodedToken = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(rawToken));

                // Read frontend URL from configuration or fallback to local React development port
                var frontendUrl = _configuration["FrontendSettings:ResetPasswordUrl"] ?? "http://localhost:5174/reset-password";
                var resetLink = $"{frontendUrl}?email={Uri.EscapeDataString(user.Email!)}&token={encodedToken}";

                _logger.LogInformation("Password reset token generated successfully for user: {Email}", user.Email);

                // Build HTML body for the password reset email
                var emailBody = $@"
                    <div style='font-family: Arial, sans-serif; padding: 20px;'>
                        <h2>Password Reset Request</h2>
                        <p>Hello {user.FullName ?? "User"},</p>
                        <p>We received a request to reset your password. Click the link below to proceed:</p>
                        <p><a href='{resetLink}' style='background: #007bff; color: white; padding: 10px 20px; text-decoration: none; border-radius: 5px;'>Reset Password</a></p>
                        <p>If you did not request this, please ignore this email.</p>
                    </div>";

                // Send email using IEmailService
                await _emailService.SendEmailAsync(user.Email!, "Reset Your Password - Masloohak", emailBody);

                _logger.LogInformation("Password reset email sent successfully to {Email}", user.Email);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An exception occurred during password reset process for {Email}", model.Email);
                return StatusCode(StatusCodes.Status500InternalServerError, new AuthResponseDto
                {
                    IsAuthenticated = false,
                    Message = "An unexpected error occurred while sending the email. Please try again later."
                });
            }

            return Ok(new { Message = "If this email is registered, a password reset link has been sent." });
        }

        // =========================================================================
        // RESET PASSWORD (Step 2 - Consume token and update password)
        // =========================================================================
        [HttpPost("reset-password")]
        public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var user = await _userManager.FindByEmailAsync(model.Email);
            if (user == null)
            {
                return BadRequest(new AuthResponseDto { IsAuthenticated = false, Message = "Invalid request." });
            }

            string decodedToken;
            try
            {
                decodedToken = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(model.Token));
            }
            catch
            {
                return BadRequest(new AuthResponseDto { IsAuthenticated = false, Message = "Invalid or corrupted reset token." });
            }

            var result = await _userManager.ResetPasswordAsync(user, decodedToken, model.NewPassword);
            if (!result.Succeeded)
            {
                var errors = string.Join(", ", result.Errors.Select(e => e.Description));
                return BadRequest(new AuthResponseDto { IsAuthenticated = false, Message = errors });
            }

            await _authRepository.RevokeAllUserTokensAsync(user.Id);

            return Ok(new AuthResponseDto { IsAuthenticated = true, Message = "Password has been reset successfully." });
        }

        #region Helper Methods for Token Generation

        private async Task<string> GenerateJwtTokenAsync(ApplicationUser user)
        {
            var userRoles = await _userManager.GetRolesAsync(user);

            var authClaims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id),
                new Claim(ClaimTypes.Email, user.Email ?? string.Empty),
                new Claim(ClaimTypes.Name, user.FullName ?? string.Empty),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            };

            foreach (var role in userRoles)
            {
                authClaims.Add(new Claim(ClaimTypes.Role, role));
            }

            var jwtSettings = _configuration.GetSection("JwtSettings");
            var jwtKey = jwtSettings["Secret"];

            if (string.IsNullOrEmpty(jwtKey))
                throw new InvalidOperationException("JWT Secret Key is missing in configuration section 'JwtSettings'!");

            var authSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey));

            var token = new JwtSecurityToken(
                issuer: jwtSettings["Issuer"] ?? "MasloohakAPI",
                audience: jwtSettings["Audience"] ?? "MasloohakReactApp",
                expires: DateTime.UtcNow.AddHours(1),
                claims: authClaims,
                signingCredentials: new SigningCredentials(authSigningKey, SecurityAlgorithms.HmacSha256)
            );

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        private string GenerateSecureRefreshToken()
        {
            var randomNumber = new byte[64];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(randomNumber);
            return Convert.ToBase64String(randomNumber);
        }

        // =========================================================================
        // GET CURRENT USER PROFILE (Requires valid JWT)
        // =========================================================================
        [HttpGet("profile")]
        [Authorize]
        public async Task<IActionResult> GetProfile()
        {
            // Extract the user ID safely from the JWT claims principal
            var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId))
            {
                return Unauthorized(new { Message = "Invalid session or missing user identifier." });
            }

            // Fetch the user from the database using ASP.NET Identity UserManager
            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
            {
                return NotFound(new { Message = "User not found." });
            }

            // Map to the safe response DTO containing only allowed fields
            var userProfile = new UserProfileDto
            {
                Id = user.Id,
                FullName = user.FullName ?? string.Empty,
                Email = user.Email ?? string.Empty,
                IsActive = user.IsActive
            };

            return Ok(userProfile);
        }

        #endregion
    }
}