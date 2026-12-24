using System.Buffers.Binary;
using FinancialAppApi.Extensions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace FinancialAppApi.Tests;

/// <summary>
/// The shared integration host replaces the password hasher with a single-iteration one, so a weak
/// production registration would pass every other test.
/// </summary>
public sealed class ProductionServiceRegistrationTests
{
    [Fact]
    public void PasswordsAreHashedWithTheFrameworkWorkFactor()
    {
        using var services = new ServiceCollection().AddAuthServices().BuildServiceProvider();

        var hash = Convert.FromBase64String(
            services.GetRequiredService<IPasswordHasher<string>>().HashPassword("alice", "Password123!"));

        // Identity V3 layout: format marker 0x01, PRF, then the iteration count, both big-endian.
        Assert.Equal(0x01, hash[0]);
        Assert.True(BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(5, 4)) >= 100_000);
    }
}
