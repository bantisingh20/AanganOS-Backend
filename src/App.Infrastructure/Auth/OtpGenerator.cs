using System.Security.Cryptography;
using App.Application.Auth;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace App.Infrastructure.Auth;

/// <summary>
/// Issues OTP codes. When Auth:UseDefaultOtp is true (in appsettings or an environment variable),
/// every OTP is the fixed Auth:DefaultOtp and no SMS is sent, in any environment, so a test site
/// without an SMS plan can run the whole flow. Keep it false on the live site: anyone who knows the
/// code could sign in as any user. A warning is logged at startup whenever it is on.
/// </summary>
public sealed class OtpGenerator : IOtpGenerator
{
    private readonly string? _fixedOtp;

    public OtpGenerator(IOptions<AuthOptions> options, IHostEnvironment environment, ILogger<OtpGenerator> logger)
    {
        var auth = options.Value;
        var defaultOtp = auth.DefaultOtp?.Trim();
        if (auth.UseDefaultOtp && !string.IsNullOrEmpty(defaultOtp))
        {
            _fixedOtp = defaultOtp;
            if (environment.IsDevelopment())
            {
                logger.LogWarning("Auth:UseDefaultOtp is ON ({Environment}): every OTP is the fixed test code.", environment.EnvironmentName);
            }
            else
            {
                logger.LogError("Auth:UseDefaultOtp is ON in {Environment}: every OTP is the fixed test code and no SMS is sent. Turn it off before going live.", environment.EnvironmentName);
            }
        }
    }

    public OtpResult Generate(int length) =>
        _fixedOtp is not null
            ? new OtpResult(_fixedOtp, true)
            : new OtpResult(GenerateNumericCode(length), false);

    private static string GenerateNumericCode(int length)
    {
        var digits = length is >= 4 and <= 10 ? length : 6;
        var buffer = new char[digits];
        for (var i = 0; i < digits; i++)
        {
            buffer[i] = (char)('0' + RandomNumberGenerator.GetInt32(0, 10));
        }

        return new string(buffer);
    }
}
