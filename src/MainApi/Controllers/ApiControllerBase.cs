using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MainApi.Controllers;

[ApiController]
[Authorize]
[Produces("application/json")]
public abstract class ApiControllerBase : ControllerBase
{
    protected bool TryGetAuthenticatedOwnerId(out Guid ownerId)
    {
        var claimValue = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        return Guid.TryParse(claimValue, out ownerId) && ownerId != Guid.Empty;
    }

    protected ActionResult UnauthorizedOwnerResult() =>
        Unauthorized(new { message = "Token JWT inválido ou sem identificador do usuário." });
}
