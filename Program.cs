using Microsoft.AspNetCore.Diagnostics;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

// Api token from config or env (fallback to a default for local dev)
var apiToken = builder.Configuration["ApiToken"] ?? Environment.GetEnvironmentVariable("API_TOKEN") ?? "secrettoken";

// (optional) swagger for quick testing
builder.Services.AddOpenApi();

var app = builder.Build();

// Custom JSON exception middleware (outermost to ensure consistent JSON error responses)
app.UseMiddleware<JsonExceptionMiddleware>();

// Request / Response logging middleware
app.UseMiddleware<RequestResponseLoggingMiddleware>();

// Authentication middleware (validates Authorization: Bearer <token>)
app.UseMiddleware<TokenAuthMiddleware>(apiToken);

// Keep HTTPS and Swagger
app.UseHttpsRedirection();

if (app.Environment.IsDevelopment())
{
    // app.UseSwagger();
    // app.UseSwaggerUI();
}

// In-memory store (single-file — no services or controllers)
var users = new List<User>
{
    new(1, "Alice", "alice@example.com"),
    new(2, "Bob", "bob@example.com")
};
var nextId = 3;
var usersLock = new object();

// Endpoints
app.MapGet("/users", (ILogger<Program> logger) =>
{
    lock (usersLock)
    {
        return Results.Ok(users.Select(u => u).ToList());
    }
})
.WithName("GetUsers");

app.MapGet("/users/{id:int}", (int id, ILogger<Program> logger) =>
{
    lock (usersLock)
    {
        var user = users.FirstOrDefault(u => u.Id == id);
        return user is null ? Results.NotFound() : Results.Ok(user);
    }
})
.WithName("GetUserById");

app.MapPost("/users", (CreateUserDto dto, ILogger<Program> logger) =>
{
    ValidateCreateUserDto(dto);

    User created;
    lock (usersLock)
    {
        created = new User(nextId++, dto.Name!.Trim(), dto.Email!.Trim());
        users.Add(created);
    }

    return Results.Created($"/users/{created.Id}", created);
})
.WithName("AddUser");

app.MapPut("/users/{id:int}", (int id, CreateUserDto dto, ILogger<Program> logger) =>
{
    ValidateCreateUserDto(dto);

    lock (usersLock)
    {
        var idx = users.FindIndex(u => u.Id == id);
        if (idx == -1) return Results.NotFound();

        users[idx] = new User(id, dto.Name!.Trim(), dto.Email!.Trim());
    }

    return Results.NoContent();
})
.WithName("UpdateUser");

app.MapDelete("/users/{id:int}", (int id, ILogger<Program> logger) =>
{
    lock (usersLock)
    {
        var removed = users.RemoveAll(u => u.Id == id);
        if (removed == 0) return Results.NotFound();
    }

    return Results.NoContent();
})
.WithName("DeleteUser");

app.Run();

// Helper validation (throws ArgumentException on invalid input)
static void ValidateCreateUserDto(CreateUserDto? dto)
{
    if (dto is null) throw new ArgumentException("Request body is missing or malformed.");
    if (string.IsNullOrWhiteSpace(dto.Name)) throw new ArgumentException("Name is required.");
    if (string.IsNullOrWhiteSpace(dto.Email)) throw new ArgumentException("Email is required.");
}

// Simple types declared inline in Program.cs (no separate model files)
public record User(int Id, string Name, string Email);
public record CreateUserDto(string? Name, string? Email);

// --------------------------
// Middleware implementations
// --------------------------

internal sealed class JsonExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<JsonExceptionMiddleware> _logger;

    public JsonExceptionMiddleware(RequestDelegate next, ILogger<JsonExceptionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var errorId = Guid.NewGuid();
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception. ErrorId: {ErrorId}", errorId);

            if (context.Response.HasStarted)
            {
                _logger.LogWarning("Response has already started, cannot write JSON error");
                throw;
            }

            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json";

            var payload = new
            {
                error = "An unexpected error occurred.",
                errorId
            };

            await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
        }
    }
}

internal sealed class RequestResponseLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<RequestResponseLoggingMiddleware> _logger;

    public RequestResponseLoggingMiddleware(RequestDelegate next, ILogger<RequestResponseLoggingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var start = DateTime.UtcNow;

        // Read request body (if any)
        string? requestBody = null;
        try
        {
            request.EnableBuffering();
            if (request.ContentLength > 0 && request.Body.CanSeek)
            {
                request.Body.Position = 0;
                using var sr = new StreamReader(request.Body, Encoding.UTF8, leaveOpen: true);
                requestBody = await sr.ReadToEndAsync();
                request.Body.Position = 0;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read request body");
        }

        // Swap response body to capture it
        var originalBodyStream = context.Response.Body;
        await using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;

        try
        {
            await _next(context);

            // Read response
            context.Response.Body.Seek(0, SeekOrigin.Begin);
            var responseText = await new StreamReader(context.Response.Body).ReadToEndAsync();
            context.Response.Body.Seek(0, SeekOrigin.Begin);

            var duration = DateTime.UtcNow - start;

            _logger.LogInformation(
                "HTTP {Method} {Path} responded {StatusCode} in {Duration}ms\nRequestBody: {RequestBody}\nResponseBody: {ResponseBody}",
                request.Method,
                request.Path + context.Request.QueryString,
                context.Response.StatusCode,
                (int)duration.TotalMilliseconds,
                Truncate(requestBody),
                Truncate(responseText)
            );

            // copy the contents of the new memory stream (which contains the response) to the original stream.
            await responseBody.CopyToAsync(originalBodyStream);
        }
        finally
        {
            context.Response.Body = originalBodyStream;
        }

        static string? Truncate(string? s, int max = 2000) =>
            string.IsNullOrEmpty(s) ? s : (s.Length <= max ? s : s.Substring(0, max) + "...(truncated)");
    }
}

internal sealed class TokenAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly string _validToken;
    private readonly ILogger<TokenAuthMiddleware> _logger;

    // allow unauthenticated paths (swagger/openapi)
    private static readonly string[] _excludedPrefixes = new[]
    {
        "/swagger",
        "/swagger/index.html",
        "/swagger/v1/swagger.json",
        "/openapi",
        "/favicon.ico"
    };

    public TokenAuthMiddleware(RequestDelegate next, ILogger<TokenAuthMiddleware> logger, string validToken)
    {
        _next = next;
        _logger = logger;
        _validToken = validToken;
    }

    // Note: UseMiddleware allows passing the token as an argument (see app.UseMiddleware<TokenAuthMiddleware>(apiToken))
    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";

        // allow excluded prefixes without token
        if (_excludedPrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            await _next(context);
            return;
        }

        if (!context.Request.Headers.TryGetValue("Authorization", out var authHeaderValues))
        {
            await Deny(context, "Missing Authorization header");
            return;
        }

        var authHeader = authHeaderValues.First();
        if (!authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            await Deny(context, "Invalid Authorization scheme");
            return;
        }

        var token = authHeader.Substring("Bearer ".Length).Trim();
        if (string.IsNullOrEmpty(token) || !ValidateToken(token))
        {
            await Deny(context, "Invalid or expired token");
            return;
        }

        // token is valid, proceed
        await _next(context);

        bool ValidateToken(string t) => string.Equals(t, _validToken, StringComparison.Ordinal);
    }

    private async Task Deny(HttpContext context, string reason)
    {
        _logger.LogWarning("Unauthorized request to {Path}: {Reason}", context.Request.Path, reason);

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.ContentType = "application/json";
        var payload = new { error = "Unauthorized", reason };
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
