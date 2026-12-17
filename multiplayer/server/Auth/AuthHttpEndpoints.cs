using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Server.Auth;

/// <summary>
/// JSON over HTTP for the account handshake: register, log in for a one-time WebSocket ticket, and create a character.
/// </summary>
/// <remarks>
/// <para>
/// These are the only HTTP routes the server exposes. They are thin wrappers: credential checking, ticket issuance and
/// character ownership all live in <see cref="LoginTicketService"/> so they are exercised directly by unit tests.
/// </para>
/// <para>
/// Responses never contain the password. The ticket appears only in the body of a successful login response (and is
/// never logged). Routes are unauthenticated on purpose — the credential is the proof — and CORS is open because the
/// browser client is served from another origin and the API uses no cookies or ambient authority.
/// </para>
/// </remarks>
public static class AuthHttpEndpoints {
    /// <summary>Largest request body accepted (username + password + character name); anything larger is refused.</summary>
    public const int MaxRequestBodyBytes = 4096;

    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Adds permissive CORS headers and answers preflight requests for <c>/auth/*</c>.</summary>
    public static void UseAuthCors(WebApplication app) {
        ArgumentNullException.ThrowIfNull(app);
        app.Use(async (context, next) => {
            if (context.Request.Path.StartsWithSegments("/auth")) {
                context.Response.Headers.AccessControlAllowOrigin = "*";
                context.Response.Headers.AccessControlAllowHeaders = "Content-Type";
                context.Response.Headers.AccessControlAllowMethods = "POST, OPTIONS";
                if (HttpMethods.IsOptions(context.Request.Method)) {
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
            }

            await next();
        });
    }

    /// <summary>Maps <c>POST /auth/register</c>, <c>POST /auth/login</c>, and <c>POST /auth/characters</c>.</summary>
    /// <param name="app">Web application to map the routes onto.</param>
    /// <param name="service">Login/ticket service behind the routes.</param>
    /// <param name="clientIpResolver">Resolves the client address for login rate limiting; null uses the socket peer only.</param>
    public static void MapAuthEndpoints(WebApplication app, LoginTicketService service, ClientIpResolver? clientIpResolver = null) {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(service);

        string? ResolveClientIp(HttpContext context) {
            var remote = context.Connection.RemoteIpAddress;
            if (clientIpResolver is null) {
                return remote?.ToString();
            }

            var forwarded = context.Request.Headers["X-Forwarded-For"].ToString();
            return clientIpResolver.ResolveOrNull(remote, forwarded)?.ToString();
        }

        app.MapPost("/auth/register", async (HttpContext context) => {
            var request = await ReadJsonAsync<RegisterRequest>(context.Request, context.RequestAborted);
            if (request is null) {
                return BadRequest("invalid_request", "Request body is required.");
            }

            var result = await service.RegisterAsync(request.Username, request.Password, context.RequestAborted);
            if (result.Succeeded && result.Account is not null) {
                return Results.Json(
                    new {
                        accountId = result.Account.AccountId,
                        username = result.Account.Username,
                        role = result.Account.Role.ToDbValue(),
                    },
                    statusCode: StatusCodes.Status201Created);
            }

            var error = result.Error switch {
                RegisterError.UsernameTaken => "username_taken",
                RegisterError.WeakPassword => "weak_password",
                RegisterError.InvalidUsername => "invalid_username",
                _ => "invalid_request",
            };
            var status = result.Error == RegisterError.UsernameTaken
                ? StatusCodes.Status409Conflict
                : StatusCodes.Status400BadRequest;
            return Results.Json(new { error, message = result.Message }, statusCode: status);
        });

        app.MapPost("/auth/login", async (HttpContext context) => {
            var request = await ReadJsonAsync<LoginRequest>(context.Request, context.RequestAborted);
            if (request is null) {
                return BadRequest("invalid_request", "Request body is required.");
            }

            var result = await service.LoginAsync(request.Username, request.Password, ResolveClientIp(context), context.RequestAborted);
            if (result.RateLimited) {
                return TooManyAttempts(context, result.RetryAfter);
            }

            if (!result.Succeeded || result.Account is null || result.Ticket is null) {
                return Results.Json(
                    new { error = "invalid_credentials", message = result.Message },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var characters = result.Characters
                .Select(character => new { characterId = character.CharacterId, name = character.Name })
                .ToArray();
            return Results.Json(
                new {
                    ticket = result.Ticket,
                    expiresAtUtc = result.ExpiresAtUtc.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    accountId = result.Account.AccountId,
                    username = result.Account.Username,
                    role = result.Account.Role.ToDbValue(),
                    characters,
                },
                statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/auth/characters", async (HttpContext context) => {
            var request = await ReadJsonAsync<CreateCharacterRequest>(context.Request, context.RequestAborted);
            if (request is null) {
                return BadRequest("invalid_request", "Request body is required.");
            }

            var result = await service.CreateCharacterAsync(
                request.Username,
                request.Password,
                request.CharacterName,
                ResolveClientIp(context),
                context.RequestAborted);
            if (result.RateLimited) {
                return TooManyAttempts(context, result.RetryAfter);
            }

            if (result.Succeeded && result.Character is not null) {
                return Results.Json(
                    new { characterId = result.Character.CharacterId, name = result.Character.Name },
                    statusCode: StatusCodes.Status201Created);
            }

            if (result.Unauthorized) {
                return Results.Json(
                    new { error = "invalid_credentials", message = result.Message },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var (error, status) = result.Error switch {
                Characters.CharacterCreateError.InvalidName => ("invalid_character_name", StatusCodes.Status400BadRequest),
                Characters.CharacterCreateError.DuplicateName => ("character_name_taken", StatusCodes.Status409Conflict),
                _ => ("invalid_request", StatusCodes.Status400BadRequest),
            };
            return Results.Json(new { error, message = result.Message }, statusCode: status);
        });
    }

    private static IResult TooManyAttempts(HttpContext context, TimeSpan retryAfter) {
        var seconds = retryAfter > TimeSpan.Zero
            ? (long)Math.Ceiling(retryAfter.TotalSeconds)
            : 1;
        context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(
            new { error = "too_many_attempts", message = AuthMessages.TooManyAttempts, retryAfterSeconds = seconds },
            statusCode: StatusCodes.Status429TooManyRequests);
    }

    private static IResult BadRequest(string error, string message) =>
        Results.Json(new { error, message }, statusCode: StatusCodes.Status400BadRequest);

    private static async Task<T?> ReadJsonAsync<T>(HttpRequest request, CancellationToken cancellationToken) where T : class {
        if (request.ContentLength is > MaxRequestBodyBytes) {
            return null;
        }

        try {
            using var buffer = new MemoryStream();
            var chunk = new byte[1024];
            var total = 0;
            while (true) {
                var read = await request.Body.ReadAsync(chunk, cancellationToken);
                if (read == 0) {
                    break;
                }

                total += read;
                if (total > MaxRequestBodyBytes) {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            if (buffer.Length == 0) {
                return null;
            }

            var json = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        } catch (JsonException) {
            return null;
        } catch (IOException) {
            return null;
        }
    }

    /// <summary>Body of <c>POST /auth/register</c>.</summary>
    public sealed record RegisterRequest(string? Username, string? Password);

    /// <summary>Body of <c>POST /auth/login</c>.</summary>
    public sealed record LoginRequest(string? Username, string? Password);

    /// <summary>Body of <c>POST /auth/characters</c>.</summary>
    public sealed record CreateCharacterRequest(string? Username, string? Password, string? CharacterName);
}
