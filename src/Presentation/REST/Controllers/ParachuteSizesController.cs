using Auth.Application.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Sessions.Application.Services;

namespace REST.Controllers;

/// <summary>
/// The parachute sizes a swimmer saves to pick from when logging a timed swim. A swim is sent the chosen size's dimensions, not its id.
/// </summary>
[ApiController]
[Authorize]
[Route("api/timed-swims/parachute-sizes")]
public sealed class ParachuteSizesController(ParachuteSizeService sizes, ICurrentUserAccessor currentUser) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(await sizes.ListAsync(currentUser.UserId, cancellationToken));

    [HttpPost]
    public Task<IActionResult> Create([FromBody] ParachuteSizeRequest request, CancellationToken cancellationToken) =>
        Save(async () => Ok(await sizes.CreateAsync(currentUser.UserId, request, cancellationToken)));

    [HttpPut("{id:guid}")]
    public Task<IActionResult> Update(Guid id, [FromBody] ParachuteSizeRequest request, CancellationToken cancellationToken) =>
        Save(async () => await sizes.UpdateAsync(currentUser.UserId, id, request, cancellationToken) is { } updated ? Ok(updated) : NotFound());

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken) =>
        await sizes.DeleteAsync(currentUser.UserId, id, cancellationToken) ? NoContent() : NotFound();

    private async Task<IActionResult> Save(Func<Task<IActionResult>> save)
    {
        try
        {
            return await save();
        }
        catch (InvalidParachuteSizeException ex)
        {
            return BadRequest(new { error = ex.Message, problems = ex.Problems });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Two saves of one name at once both pass the service's check; the unique index stops the second.
            const string problem = "you already have a parachute size with that name";
            return BadRequest(new { error = new InvalidParachuteSizeException([problem]).Message, problems = new[] { problem } });
        }
    }
}
