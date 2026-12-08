using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Backend.Data;
using Backend.Models;
using LinqToDB;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Backend.Tests;

public class AuthorizationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public AuthorizationTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Request_without_token_returns_401()
    {
        // Act: call a protected endpoint with no Authorization header
        var response = await _client.GetAsync("/api/auth/users");

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Employee_cannot_list_users()
    {
        // Arrange: a logged-in employee
        var token = await _factory.TokenForNewUser("employee");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Act
        var response = await _client.GetAsync("/api/auth/users");

        // Assert: valid token, wrong role
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Accountant_can_list_users()
    {
        // Arrange: a logged-in accountant
        var token = await _factory.TokenForNewUser("accountant");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Act
        var response = await _client.GetAsync("/api/auth/users");

        // Assert: allowed role gets the list
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Admin_cannot_approve_or_reject_leave_requests()
    {
        // Arrange: a logged-in admin (system owner, not the accountant)
        var token = await _factory.TokenForNewUser("admin");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var requestId = Guid.NewGuid();

        // Act
        var approve = await _client.PostAsync($"/api/leave-requests/{requestId}/approve", null);
        var reject = await _client.PostAsJsonAsync($"/api/leave-requests/{requestId}/reject", new { reason = "No" });

        // Assert: only the accountant reviews requests
        Assert.Equal(HttpStatusCode.Forbidden, approve.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, reject.StatusCode);
    }

    [Fact]
    public async Task Employee_cannot_read_another_employees_leave_request()
    {
        // Arrange: seed employee A's request directly; this test targets read authorization.
        Guid requestId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var owner = new User
            {
                FullName = "Employee A",
                Email = $"employee-a-{Guid.NewGuid():N}@example.com",
                PasswordHash = "unused",
                Role = "employee"
            };
            await db.InsertAsync(owner);

            var request = new LeaveRequest
            {
                UserId = owner.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                StartDate = new DateOnly(2027, 2, 1),
                EndDate = new DateOnly(2027, 2, 2),
                RequestedDays = 2,
                RequestedHours = 16
            };
            await db.InsertAsync(request);
            requestId = request.Id;
        }

        // Act: employee B asks for A's request by id
        var tokenB = await _factory.TokenForNewUser("employee");
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);
        var response = await _client.GetAsync($"/api/leaverequests/{requestId}");

        // Assert: same answer as a request that does not exist
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Token_with_changed_role_returns_401()
    {
        // Arrange: a real employee token
        var token = await _factory.TokenForNewUser("employee");

        // A JWT has three parts separated by dots: header.payload.signature
        var parts = token.Split('.');

        // The payload is only encoded, not encrypted, so anyone can read it
        var payload = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[1]));

        // The attacker changes the role from employee to admin
        var fakePayload = payload.Replace("\"employee\"", "\"admin\"");

        // Make sure the role was really changed, otherwise the test proves nothing
        Assert.NotEqual(payload, fakePayload);

        // The signature stays the old one: without the secret key it cannot be recalculated
        var fakeToken = $"{parts[0]}.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(fakePayload))}.{parts[2]}";
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fakeToken);

        // Act: call an endpoint that only admin and accountant can use
        var response = await _client.GetAsync("/api/auth/users");

        // Assert: the signature no longer matches the payload, so the token is rejected
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}