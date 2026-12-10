using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using NextTrain.Api.Services;

namespace NextTrain.Api.Controllers
{
    /// <summary>
    /// Tokens for Apple Maps (MapKit JS), which draws the app's map. MapKit asks for a token when the map loads and
    /// again before it expires. A token is a JWT signed with our MapKit private key, which stays on the server.
    ///
    /// Settings (from Apple's developer account): MapKit:TeamId, MapKit:KeyId, and MapKit:PrivateKey (the .p8 file's
    /// contents). Until they're set, this answers 404 and the app has no map.
    /// </summary>
    [ApiController]
    [Route("mapkit")]
    public class MapKitController : ControllerBase
    {
        // Short, so a copied token is soon useless; MapKit fetches a new one on its own.
        public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(30);

        // One signed token per origin is handed out this long, so it still has at least 5 minutes left when it arrives.
        public static readonly TimeSpan TokenReuse = TimeSpan.FromMinutes(25);

        // GET /mapkit/token: a JWT as plain text, locked to the calling site (its Origin) so it only works there.
        // Only the app's own origins get one: the configured CORS origins, plus same-origin calls in Development
        // (the Vite proxy sends no Origin).
        [HttpGet("token")]
        public IActionResult GetToken([FromServices] IConfiguration config, [FromServices] IWebHostEnvironment env, [FromServices] IMemoryCache cache)
        {
            string? teamId = config["MapKit:TeamId"], keyId = config["MapKit:KeyId"], privateKey = config["MapKit:PrivateKey"];
            if (string.IsNullOrWhiteSpace(teamId) || string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(privateKey))
            {
                return Problem("Maps aren't set up on this server.", statusCode: StatusCodes.Status404NotFound);
            }

            string? origin = Request.Headers.Origin;
            var allowed = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
            if (origin is null ? !env.IsDevelopment() : !allowed.Contains(origin))
            {
                return Problem("This site can't use NextTrain's maps.", statusCode: StatusCodes.Status403Forbidden);
            }

            Response.Headers.CacheControl = "no-store";
            // Signing (and importing the key) on every map load is wasted work: reuse the origin's token.
            var token = cache.GetOrCreate(("mapkit-token", origin), entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TokenReuse;
                return CreateToken(teamId, keyId, privateKey, origin, DateTimeOffset.UtcNow);
            })!;
            return Content(token, "text/plain");
        }

        public static string CreateToken(string teamId, string keyId, string privateKeyPem, string? origin, DateTimeOffset now)
        {
            var claims = new Dictionary<string, object>
            {
                ["iss"] = teamId,
                ["iat"] = now.ToUnixTimeSeconds(),
                ["exp"] = now.Add(TokenLifetime).ToUnixTimeSeconds(),
            };
            if (origin is not null) claims["origin"] = origin;
            return AppleJwt.Create(keyId, privateKeyPem, claims);
        }
    }
}
