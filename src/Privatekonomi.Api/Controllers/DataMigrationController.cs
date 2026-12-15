using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Privatekonomi.Api.Services;
using Privatekonomi.Core.Services.DataMigration;

namespace Privatekonomi.Api.Controllers;

[ApiController]
[Authorize(AuthenticationSchemes = ApiAuthentication.Scheme)]
[Route("api/data-migration")]
public sealed class DataMigrationController : ControllerBase
{
    private readonly IDataMigrationService _migrationService;
    private readonly ApiCurrentUserService _currentUser;

    public DataMigrationController(
        IDataMigrationService migrationService,
        ApiCurrentUserService currentUser)
    {
        _migrationService = migrationService;
        _currentUser = currentUser;
    }

    [HttpPost("preview")]
    [ProducesResponseType(typeof(DataMigrationPreview), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Preview(
        [FromBody] DataMigrationRequest request,
        CancellationToken cancellationToken)
    {
        var user = await _currentUser.GetValidatedUserAsync();
        if (user is null)
            return Unauthorized();
        if (!user.IsSystemAdmin)
            return Forbid();

        var result = await _migrationService.PreviewAsync(request, cancellationToken);
        return Ok(result);
    }

    [HttpPost]
    [ProducesResponseType(typeof(DataMigrationResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DataMigrationResult), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Migrate(
        [FromBody] DataMigrationRequest request,
        CancellationToken cancellationToken)
    {
        var user = await _currentUser.GetValidatedUserAsync();
        if (user is null)
            return Unauthorized();
        if (!user.IsSystemAdmin)
            return Forbid();

        var result = await _migrationService.MigrateAsync(request, cancellationToken);
        return result.Success ? Ok(result) : BadRequest(result);
    }
}
