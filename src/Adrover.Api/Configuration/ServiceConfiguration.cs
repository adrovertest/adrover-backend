using Adrover.Application.Services;
using Adrover.Application.Validators;
using Adrover.Data.Context;
using Adrover.Data.Repositories;
using Adrover.Infrastructure.Services;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using System.Text;
using System.Security.Claims;
using Adrover.Domain.Entities;
using Microsoft.AspNetCore.Routing;

namespace Adrover.Api.Configuration;

/// <summary>
/// Dependency injection and service configuration
/// </summary>
public static class ServiceConfiguration
{
    public static IServiceCollection AddApplicationServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // Database
        services.AddDbContext<AdRoverDbContext>(options =>
            options.UseSqlServer(configuration.GetConnectionString("DefaultConnection")));

        services.AddValidatorsFromAssemblyContaining<RegisterRequestValidator>();

        // JWT Configuration
        var jwtSettings = configuration.GetSection("Jwt");
        var secretKey = jwtSettings["SecretKey"] ?? throw new InvalidOperationException("JWT SecretKey not configured");
        var issuer = jwtSettings["Issuer"] ?? "adrover.api";
        var audience = jwtSettings["Audience"] ?? "adrover.clients";
        var expirationMinutes = int.Parse(jwtSettings["ExpirationMinutes"] ?? "15");

        services.AddSingleton<ITokenService>(new TokenService(secretKey, issuer, audience, expirationMinutes));

        // Authentication
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = true;
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async context =>
                    {
                        var impersonation = context.Principal?.FindFirst("client_impersonation")?.Value;
                        if (impersonation != null)
                        {
                            var subject = context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                            if (!Guid.TryParse(impersonation, out var sessionId) || !Guid.TryParse(subject, out var clientId))
                            {
                                context.Fail("Invalid client access session.");
                                return;
                            }
                            var db = context.HttpContext.RequestServices.GetRequiredService<AdRoverDbContext>();
                            var session = await db.ClientImpersonationSessions.AsNoTracking()
                                .SingleOrDefaultAsync(s => s.Id == sessionId && s.ClientId == clientId);
                            var admin = session == null ? null : await db.Users.AsNoTracking()
                                .SingleOrDefaultAsync(u => u.Id == session.AdminId);
                            var client = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == clientId);
                            if (session == null || session.EndedAt != null || session.ExpiresAt <= DateTime.UtcNow ||
                                admin == null || !admin.IsActive || admin.Role != UserRole.SuperAdmin ||
                                TokenService.GetDriverVersion(admin.PasswordHash) != session.AdminVersion ||
                                client == null || !client.IsActive || client.Role != UserRole.Client)
                            {
                                context.Fail("Client access session has expired.");
                                return;
                            }
                            var request = context.HttpContext.Request;
                            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) &&
                                !HttpMethods.IsOptions(request.Method))
                            {
                                var route = (context.HttpContext.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unknown route";
                                db.AuditLogs.Add(new AuditLog
                                {
                                    Id = Guid.NewGuid(), UserId = session.AdminId,
                                    Action = $"Client access attempt: {request.Method} {route}",
                                    EntityName = "User", EntityId = clientId.ToString(), CreatedAt = DateTime.UtcNow
                                });
                                await db.SaveChangesAsync();
                            }
                            return;
                        }
                        if (context.Principal?.FindFirst("driver_account")?.Value != "true")
                            return;
                        var id = context.Principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                        var version = context.Principal.FindFirst("driver_version")?.Value;
                        if (!Guid.TryParse(id, out var driverId) || string.IsNullOrEmpty(version))
                        {
                            context.Fail("Invalid driver session.");
                            return;
                        }
                        var driverDb = context.HttpContext.RequestServices.GetRequiredService<AdRoverDbContext>();
                        var driver = await driverDb.Drivers.AsNoTracking()
                            .SingleOrDefaultAsync(d => d.Id == driverId);
                        if (driver == null || !driver.IsActive ||
                            TokenService.GetDriverVersion(driver.PasswordHash) != version)
                            context.Fail("Driver session has expired.");
                    }
                };
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
                    ValidateIssuer = true,
                    ValidIssuer = issuer,
                    ValidateAudience = true,
                    ValidAudience = audience,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero
                };
            });

        services.AddAuthorization(options =>
        {
            options.AddPolicy("SuperAdminOnly", policy => policy.RequireRole("SuperAdmin"));
        });

        // OTP (MSG91)
        services.AddMemoryCache();
        services.AddHttpClient("notifications", client => client.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Adrover.Backend.Services.OtpService>();
        services.AddScoped<Adrover.Api.Services.RegistrationEmailOtpService>();
        services.AddSingleton<Adrover.Api.Services.IRegistrationOtpSender, Adrover.Api.Services.SmtpRegistrationOtpSender>();
        services.AddSingleton<Adrover.Api.Services.IPasswordResetSender, Adrover.Api.Services.SmtpRegistrationOtpSender>();
        services.AddScoped<Adrover.Api.Services.PasswordResetService>();
        services.AddScoped<Adrover.Backend.Services.InquiryService>();
        services.AddScoped<Adrover.Backend.Services.IntelisaAuthService>();

        // Infrastructure Services
        services.AddSingleton<IPasswordService, PasswordService>();

        var smtpSettings = configuration.GetSection("Smtp");
        services.AddSingleton<IEmailService>(new EmailService(
            smtpSettings["Host"] ?? "smtp.gmail.com",
            int.Parse(smtpSettings["Port"] ?? "587"),
            smtpSettings["Username"] ?? string.Empty,
            smtpSettings["Password"] ?? string.Empty,
            smtpSettings["FromEmail"] ?? string.Empty,
            smtpSettings["FromName"] ?? "Adrover"
        ));

        services.AddHttpClient<IPaymentGatewayService, RazorpayPaymentService>();
        services.AddHttpClient<IPaymentLinkGateway, RazorpayPaymentService>();
        services.AddSingleton<PaymentLinkEmailSender>();
        services.AddScoped<AdminCampaignPaymentService>();

        var azureSettings = configuration.GetSection("AzureBlob");
        services.AddSingleton<IFileStorageService>(new AzureBlobStorageService(
            azureSettings["ConnectionString"] ?? string.Empty
        ));

        // Repositories
        services.AddScoped(typeof(IRepository<>), typeof(Repository<>));
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IAdvertisementRepository, AdvertisementRepository>();
        services.AddScoped<IPaymentRepository, PaymentRepository>();
        services.AddScoped<IWalletRepository, WalletRepository>();
        services.AddScoped<INotificationRepository, NotificationRepository>();

        // Application Services
        services.AddScoped<IUserService, UserService>();
        services.AddScoped<IAdvertisementService, AdvertisementService>();
        services.AddScoped<IPaymentService, PaymentService>();
        services.AddScoped<CampaignRefundService>();
        services.AddScoped<IWalletService, WalletService>();
        services.AddScoped<INotificationService, NotificationService>();

        // CORS
        var allowedOrigins = configuration.GetSection("AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
        services.AddCors(options =>
        {
            options.AddDefaultPolicy(builder =>
            {
                builder.WithOrigins(allowedOrigins)
                    .AllowAnyMethod()
                    .AllowAnyHeader()
                    .AllowCredentials();
            });
        });

        return services;
    }

    public static IApplicationBuilder UseApplicationMiddleware(
        this IApplicationBuilder app,
        IWebHostEnvironment env)
    {
        app.UseHttpsRedirection();
        app.UseRouting();
        app.UseCors();
        app.UseAuthentication();
        app.UseAuthorization();

        return app;
    }
}
