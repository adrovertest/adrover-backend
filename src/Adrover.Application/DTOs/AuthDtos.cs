namespace Adrover.Application.DTOs.Auth;

public class RegisterRequest
{
    public string Email { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Role { get; set; } = "Client";
    public string? EmailOtp { get; set; }
    public Adrover.Application.DTOs.Advertisement.RegistrationDraftRequest? Advertisement { get; set; }
}

public class SendEmailOtpRequest
{
    public string Email { get; set; } = string.Empty;
}

public class VerifyEmailOtpRequest
{
    public string Email { get; set; } = string.Empty;
    public string? Code { get; set; }
}

public class CheckRegistrationPhoneRequest : VerifyEmailOtpRequest
{
    public string Phone { get; set; } = string.Empty;
}

public class CheckRegistrationContactRequest
{
    public string? Email { get; set; }
    public string? Phone { get; set; }
}

public class PasswordResetRequest
{
    public string Email { get; set; } = string.Empty;
}

public class CompletePasswordResetRequest : PasswordResetRequest
{
    public string Code { get; set; } = string.Empty;
    public string NewPassword { get; set; } = string.Empty;
}

public class LoginRequest
{
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public class RefreshTokenRequest
{
    public string RefreshToken { get; set; } = string.Empty;
}

public class AuthResponse
{
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public int ExpiresIn { get; set; }
    public string TokenType { get; set; } = "Bearer";
}

public class UserDto
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string? ProfileImageUrl { get; set; }
    public bool IsActive { get; set; }
    public bool IsEmailVerified { get; set; }
    public bool IsPhoneVerified { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }
}

public class UpdateUserRequest
{
    public string FullName { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
}

public class ChangePasswordRequest
{
    public string CurrentPassword { get; set; } = string.Empty;
    public string NewPassword { get; set; } = string.Empty;
}
