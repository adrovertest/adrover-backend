using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;
using FluentValidation;
using Adrover.Application.DTOs;
using Adrover.Application.DTOs.Auth;
using Adrover.Data.Repositories;
using Adrover.Infrastructure.Services;
using Adrover.Domain.Entities;
using Adrover.Domain.Exceptions;
using Adrover.Api.Services;

namespace Adrover.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class AuthController : ControllerBase
{
    private readonly IUserRepository _userRepository;
    private readonly ITokenService _tokenService;
    private readonly IPasswordService _passwordService;
    private readonly IValidator<RegisterRequest> _registerValidator;
    private readonly IValidator<LoginRequest> _loginValidator;
    private readonly ILogger<AuthController> _logger;
    private readonly RegistrationEmailOtpService _emailOtp;
    private readonly PasswordResetService _passwordReset;

    public AuthController(
        IUserRepository userRepository,
        ITokenService tokenService,
        IPasswordService passwordService,
        IValidator<RegisterRequest> registerValidator,
        IValidator<LoginRequest> loginValidator,
        ILogger<AuthController> logger,
        RegistrationEmailOtpService emailOtp,
        PasswordResetService passwordReset)
    {
        _emailOtp = emailOtp;
        _passwordReset = passwordReset;
        _userRepository = userRepository;
        _tokenService = tokenService;
        _passwordService = passwordService;
        _registerValidator = registerValidator;
        _loginValidator = loginValidator;
        _logger = logger;
    }

    [HttpPost("email-otp/send")]
    [RequestSizeLimit(2048)]
    public async Task<ActionResult<ApiResponse<object>>> SendEmailOtp([FromBody] SendEmailOtpRequest request, CancellationToken cancellationToken)
    {
        var email = RegistrationEmailOtpService.NormalizeEmail(request.Email);
        if (email == null)
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Enter a valid email address." });
        var result = await _emailOtp.SendAsync(email, cancellationToken);
        if (result == EmailOtpResult.EmailConflict)
            return StatusCode(409, new ApiResponse<object> { Success = false, Message = "This email is already registered. Sign in to continue." });
        if (result != EmailOtpResult.Success)
            return StatusCode(503, new ApiResponse<object> { Success = false, Message = "Email verification is temporarily unavailable. Wait before requesting a new code." });
        return Ok(new ApiResponse<object> { Success = true, Message = "If delivery is available, a verification code has been sent." });
    }

    [HttpPost("email-otp/verify")]
    [RequestSizeLimit(2048)]
    public async Task<ActionResult<ApiResponse<object>>> VerifyEmailOtp([FromBody] VerifyEmailOtpRequest request, CancellationToken cancellationToken)
    {
        var email = RegistrationEmailOtpService.NormalizeEmail(request.Email);
        if (email == null)
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Enter a valid email address." });
        var result = await _emailOtp.VerifyAsync(email, request.Code, cancellationToken);
        if (result == EmailOtpResult.Invalid)
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Invalid or expired email verification code. Request a new code if needed." });
        if (result != EmailOtpResult.Success)
            return StatusCode(503, new ApiResponse<object> { Success = false, Message = "Email verification is temporarily unavailable." });
        return Ok(new ApiResponse<object> { Success = true, Message = "Email code verified. Complete registration before it expires." });
    }

    [HttpPost("registration/check-contact")]
    [EnableRateLimiting("registration-contact")]
    [RequestSizeLimit(2048)]
    public async Task<ActionResult<ApiResponse<object>>> CheckRegistrationContact([FromBody] CheckRegistrationContactRequest request)
    {
        if ((request.Email == null) == (request.Phone == null))
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Provide either an email or a mobile number." });
        if (request.Email != null)
        {
            var email = RegistrationEmailOtpService.NormalizeEmail(request.Email);
            if (email == null)
                return BadRequest(new ApiResponse<object> { Success = false, Message = "Enter a valid email address." });
            if (await _userRepository.GetByEmailAsync(email) != null)
                return Conflict(new ApiResponse<object> { Success = false, Message = "This email is already registered. Sign in to continue." });
        }
        else
        {
            var phone = request.Phone!;
            if (phone.Length < 10 || phone.Length > 20 || phone.Any(c => c < '0' || c > '9'))
                return BadRequest(new ApiResponse<object> { Success = false, Message = "Enter 10 to 20 digits for your mobile number." });
            if (await _userRepository.GetByPhoneAsync(phone) != null)
                return Conflict(new ApiResponse<object> { Success = false, Message = "This mobile number is already registered. Use another number or sign in." });
        }
        return Ok(new ApiResponse<object> { Success = true, Message = "Available." });
    }

    [HttpPost("registration/check-phone")]
    [RequestSizeLimit(2048)]
    public async Task<ActionResult<ApiResponse<object>>> CheckRegistrationPhone([FromBody] CheckRegistrationPhoneRequest request, CancellationToken cancellationToken)
    {
        var email = RegistrationEmailOtpService.NormalizeEmail(request.Email);
        if (email == null || request.Phone == null || request.Phone.Length < 10 || request.Phone.Length > 20 || request.Phone.Any(c => c < '0' || c > '9'))
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Enter a valid email address and mobile number." });
        var result = await _emailOtp.VerifyAsync(email, request.Code, cancellationToken);
        if (result == EmailOtpResult.Invalid)
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Email code expired or invalid. Request a new code." });
        if (result != EmailOtpResult.Success)
            return StatusCode(503, new ApiResponse<object> { Success = false, Message = "Could not check the mobile number. Try again." });
        if (await _userRepository.GetByPhoneAsync(request.Phone) != null)
            return StatusCode(409, new ApiResponse<object> { Success = false, Message = "This mobile number is already registered. Use another number or sign in." });
        return Ok(new ApiResponse<object> { Success = true, Message = "Mobile number available." });
    }

    [HttpPost("register")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<ApiResponse<UserDto>>> Register([FromBody] RegisterRequest request, CancellationToken cancellationToken)
    {
        if (request.Role != "Client")
            return BadRequest(new ApiResponse<UserDto> { Success = false, Message = "Only client registration is available." });

        var validationResult = await _registerValidator.ValidateAsync(request);
        if (!validationResult.IsValid)
        {
            var errors = validationResult.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray());
            var validationException = new FluentValidation.ValidationException(validationResult.Errors);
            throw validationException;
        }

        var normalizedEmail = RegistrationEmailOtpService.NormalizeEmail(request.Email);
        if (normalizedEmail == null)
            return BadRequest(new ApiResponse<UserDto> { Success = false, Message = "Enter a valid email address." });
        request.Email = normalizedEmail;
        if (!_emailOtp.Enabled)
        {
            var existingUser = await _userRepository.GetByEmailAsync(request.Email);
            if (existingUser != null)
                throw new BusinessLogicException("Email already exists", "AUTH_001");
            var phoneUser = await _userRepository.GetByPhoneAsync(request.Phone);
            if (phoneUser != null)
                throw new BusinessLogicException("Phone number already exists", "AUTH_004");
        }

        var roleEnum = request.Role switch
        {
            "Client" => UserRole.Client,
            "Driver" => UserRole.Driver,
            "SuperAdmin" => UserRole.SuperAdmin,
            _ => UserRole.Client
        };

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = request.Email,
            Phone = request.Phone,
            FullName = request.FullName,
            PasswordHash = _emailOtp.Enabled ? string.Empty : _passwordService.HashPassword(request.Password),
            Role = roleEnum,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        if (request.Advertisement != null)
        {
            if (roleEnum != UserRole.Client)
                throw new BusinessLogicException("Only clients can register an advertisement.");
            user.Advertisements.Add(request.Advertisement.CreateAdvertisement(user.Id));
        }

        User newUser;
        if (_emailOtp.Enabled)
        {
            var result = await _emailOtp.RegisterAsync(user, request.EmailOtp, () => _passwordService.HashPassword(request.Password), cancellationToken);
            if (result == EmailOtpResult.Invalid)
                return BadRequest(new ApiResponse<UserDto> { Success = false, Message = "Invalid or expired email verification code." });
            if (result == EmailOtpResult.EmailConflict)
                return StatusCode(409, new ApiResponse<UserDto> { Success = false, Message = "This email is already registered. Sign in to continue.", Errors = ["email"] });
            if (result == EmailOtpResult.PhoneConflict)
                return StatusCode(409, new ApiResponse<UserDto> { Success = false, Message = "This mobile number is already registered. Use another number or sign in.", Errors = ["phone"] });
            if (result == EmailOtpResult.Conflict)
                return StatusCode(409, new ApiResponse<UserDto> { Success = false, Message = "Registration conflicts with an existing record. Try a new campaign draft or sign in to continue." });
            if (result != EmailOtpResult.Success)
                return StatusCode(503, new ApiResponse<UserDto> { Success = false, Message = "Email verification is temporarily unavailable." });
            newUser = user;
        }
        else
        {
            newUser = await _userRepository.AddAsync(user);
        }

        _logger.LogInformation("User registered: {Email}", request.Email);

        var userDto = MapToUserDto(newUser);
        return Ok(new ApiResponse<UserDto>
        {
            Success = true,
            Data = userDto,
            Message = "User registered successfully"
        });
    }

    [HttpPost("password-reset/check-email")]
    [EnableRateLimiting("registration-contact")]
    [RequestSizeLimit(2048)]
    public async Task<ActionResult<ApiResponse<object>>> CheckPasswordResetEmail([FromBody] PasswordResetRequest request)
    {
        var email = RegistrationEmailOtpService.NormalizeEmail(request.Email);
        if (email == null)
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Enter a valid email address." });
        var user = await _userRepository.GetByEmailAsync(email);
        if (user == null || user.Role != UserRole.Client || !user.IsActive)
            return NotFound(new ApiResponse<object> { Success = false, Message = "No active client account was found for this email." });
        return Ok(new ApiResponse<object> { Success = true, Message = "Account found. You can request a reset code." });
    }

    [HttpPost("password-reset/send")]
    [RequestSizeLimit(2048)]
    public async Task<ActionResult<ApiResponse<object>>> SendPasswordReset([FromBody] PasswordResetRequest request, CancellationToken cancellationToken)
    {
        var email = RegistrationEmailOtpService.NormalizeEmail(request.Email);
        if (email == null)
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Enter a valid email address." });
        var ip = HttpContext.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown";
        var result = await _passwordReset.SendAsync(email, ip, cancellationToken);
        if (result == PasswordResetResult.Throttled)
            return StatusCode(429, new ApiResponse<object> { Success = false, Message = "Too many requests. Please try again later." });
        if (result != PasswordResetResult.Success)
            return StatusCode(503, new ApiResponse<object> { Success = false, Message = "Password reset is temporarily unavailable." });
        return Ok(new ApiResponse<object> { Success = true, Message = "If an active client account exists, a reset code has been sent." });
    }

    [HttpPost("password-reset/complete")]
    [RequestSizeLimit(4096)]
    public async Task<ActionResult<ApiResponse<object>>> CompletePasswordReset([FromBody] CompletePasswordResetRequest request, CancellationToken cancellationToken)
    {
        var email = RegistrationEmailOtpService.NormalizeEmail(request.Email);
        var password = request.NewPassword;
        if (email == null || string.IsNullOrEmpty(password) || password.Length < 8 || System.Text.Encoding.UTF8.GetByteCount(password) > 72 ||
            !password.Any(char.IsAsciiLetterUpper) || !password.Any(char.IsAsciiLetterLower) || !password.Any(char.IsAsciiDigit) || !password.Any(c => "!@#$%^&*".Contains(c)))
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Use at least 8 characters with uppercase, lowercase, a number, and ! @ # $ % ^ & or *, up to 72 UTF-8 bytes." });
        var result = await _passwordReset.CompleteAsync(email, request.Code ?? "", password, cancellationToken);
        if (result == PasswordResetResult.Invalid)
            return BadRequest(new ApiResponse<object> { Success = false, Message = "Invalid or expired reset code." });
        if (result != PasswordResetResult.Success)
            return StatusCode(503, new ApiResponse<object> { Success = false, Message = "Password reset is temporarily unavailable." });
        return Ok(new ApiResponse<object> { Success = true, Message = "Password updated. Please sign in." });
    }

    [HttpPost("login")]
    public Task<ActionResult<ApiResponse<AuthResponse>>> Login([FromBody] LoginRequest request) =>
        LoginCoreAsync(request, requiredRole: null);

    [HttpPost("client-login")]
    public Task<ActionResult<ApiResponse<AuthResponse>>> ClientLogin([FromBody] LoginRequest request) =>
        LoginCoreAsync(request, UserRole.Client);

    [HttpPost("admin-login")]
    public Task<ActionResult<ApiResponse<AuthResponse>>> AdminLogin([FromBody] LoginRequest request) =>
        LoginCoreAsync(request, UserRole.SuperAdmin);

    private async Task<ActionResult<ApiResponse<AuthResponse>>> LoginCoreAsync(LoginRequest request, UserRole? requiredRole)
    {
        var validationResult = await _loginValidator.ValidateAsync(request);
        if (!validationResult.IsValid)
            return BadRequest(new ApiResponse<AuthResponse>
            {
                Success = false,
                Message = "Enter a valid email address and password."
            });

        var user = await _userRepository.GetByEmailAsync(request.Email);
        if (user == null)
            throw new AuthenticationException("Invalid email or password");

        if (!user.IsActive)
            throw new AuthenticationException("Account is disabled");

        if (!_passwordService.VerifyPassword(request.Password, user.PasswordHash)
            || (requiredRole.HasValue && user.Role != requiredRole.Value))
        {
            throw new AuthenticationException("Invalid email or password");
        }

        var authResponse = await IssueTokensAsync(user);

        _logger.LogInformation("User logged in: {Email}", request.Email);

        return Ok(new ApiResponse<AuthResponse>
        {
            Success = true,
            Data = authResponse,
            Message = "Login successful"
        });
    }

    private async Task<AuthResponse> IssueTokensAsync(User user)
    {
        var accessToken = _tokenService.GenerateAccessToken(user);
        var refreshToken = _tokenService.GenerateRefreshToken();

        var refreshTokenEntity = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Token = refreshToken,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        };
        user.LastLoginAt = DateTime.UtcNow;
        await _userRepository.AddRefreshTokenAsync(refreshTokenEntity);

        return new AuthResponse
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresIn = 900,
            TokenType = "Bearer"
        };
    }

    [HttpPost("refresh")]
    public async Task<ActionResult<ApiResponse<AuthResponse>>> RefreshToken([FromBody] RefreshTokenRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            throw new AuthenticationException("Refresh token is required");

        var users = await _userRepository.FindAsync(u => u.RefreshTokens.Any(rt => rt.Token == request.RefreshToken && rt.IsActive));
        var user = users.FirstOrDefault();

        if (user == null)
            throw new AuthenticationException("Invalid or expired refresh token");

        var refreshTokenEntity = user.RefreshTokens.FirstOrDefault(rt => rt.Token == request.RefreshToken && rt.IsActive);
        if (refreshTokenEntity == null)
            throw new AuthenticationException("Invalid or expired refresh token");

        if (!user.IsActive)
            throw new AuthenticationException("User not found or inactive");

        var accessToken = _tokenService.GenerateAccessToken(user);

        return Ok(new ApiResponse<AuthResponse>
        {
            Success = true,
            Data = new AuthResponse
            {
                AccessToken = accessToken,
                ExpiresIn = 900,
                TokenType = "Bearer"
            },
            Message = "Token refreshed successfully"
        });
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<ActionResult<ApiResponse<object>>> Logout()
    {
        if (User.HasClaim(claim => claim.Type == "client_impersonation"))
            return BadRequest(new ApiResponse<object> { Success = false, Message = "End the client access session instead." });
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(userId, out var userGuid))
            throw new AuthenticationException("Invalid user ID");

        var user = await _userRepository.GetByIdAsync(userGuid);
        if (user != null)
        {
            user.RefreshTokens.Clear();
            await _userRepository.UpdateAsync(user);
        }

        return Ok(new ApiResponse<object>
        {
            Success = true,
            Message = "Logged out successfully"
        });
    }

    private UserDto MapToUserDto(User user)
    {
        return new UserDto
        {
            Id = user.Id,
            Email = user.Email,
            Phone = user.Phone,
            FullName = user.FullName,
            Role = user.Role.ToString(),
            ProfileImageUrl = user.ProfileImageUrl,
            IsActive = user.IsActive,
            IsEmailVerified = user.IsEmailVerified,
            IsPhoneVerified = user.IsPhoneVerified,
            CreatedAt = user.CreatedAt,
            UpdatedAt = user.UpdatedAt,
            LastLoginAt = user.LastLoginAt
        };
    }
}
