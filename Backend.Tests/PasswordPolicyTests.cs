using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Backend.Data;
using Backend.Models;
using Backend.Services;
using LinqToDB;
using LinqToDB.Async;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Backend.Tests;

// A password must have at least 15 characters (NIST SP 800-63B-4, password as the only factor).
public class PasswordPolicyTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public PasswordPolicyTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Creating_a_user_with_a_short_password_returns_400_and_saves_nothing()
    {
        // Arrange: a logged-in admin
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await AdminToken());
        var email = $"short-{Guid.NewGuid():N}@example.com";

        // Act: 14 characters, one less than the minimum
        var response = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Short password",
            email,
            password = "fourteen-chars",
            role = "employee"
        });

        // Assert: rejected, and no user was created
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.AnyAsync(u => u.Email == email));
    }

    [Fact]
    public async Task Changing_a_password_to_a_short_one_returns_400_and_keeps_the_old_hash()
    {
        // Arrange: a logged-in admin and an existing employee
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await AdminToken());
        var employee = new User
        {
            FullName = "Employee",
            Email = $"employee-{Guid.NewGuid():N}@example.com",
            PasswordHash = "old-hash",
            Role = "employee"
        };
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().InsertAsync(employee);

        // Act
        var response = await _client.PutAsJsonAsync($"/api/auth/users/{employee.Id}", new { password = "short" });

        // Assert: rejected, and the stored hash did not change
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var check = _factory.Services.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<AppDbContext>().Users.FirstAsync(u => u.Id == employee.Id);
        Assert.Equal("old-hash", saved.PasswordHash);
    }

    // Only one admin may exist, so reuse it if a previous test created it.
    private async Task<string> AdminToken()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var admin = await db.Users.FirstOrDefaultAsync(u => u.Role == "admin");
        if (admin == null)
        {
            admin = new User { FullName = "Admin", Email = $"admin-{Guid.NewGuid():N}@example.com", PasswordHash = "unused", Role = "admin" };
            await db.InsertAsync(admin);
        }
        return scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(admin);
    }
}
