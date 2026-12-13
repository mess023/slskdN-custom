// <copyright file="StreamsController.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Streaming;

using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using slskd.Authentication;
using slskd.Core.Security;

/// <summary>GET /api/v0/streams/{contentId} — range, ticket or normal auth, single-range only. Requires Feature.Streaming.</summary>
[ApiController]
[Route("api/v{version:apiVersion}/streams")]
[ApiVersion("0")]
[Authorize(Policy = AuthPolicy.Any)]
[ValidateCsrfForCookiesOnly]
public class StreamsController : ControllerBase
{
    /// <summary>Max concurrent streams per normal (non-token) user when using normal auth.</summary>
    private const int NormalUserMaxConcurrentStreams = 5;

    private readonly IContentLocator _locator;
    private readonly IStreamSessionLimiter _limiter;
    private readonly IStreamTicketService _tickets;
    private readonly IOptionsMonitor<slskd.Options> _options;

    public StreamsController(
        IContentLocator locator,
        IStreamSessionLimiter limiter,
        IStreamTicketService tickets,
        IOptionsMonitor<slskd.Options> options)
    {
        _locator = locator ?? throw new ArgumentNullException(nameof(locator));
        _limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
        _tickets = tickets ?? throw new ArgumentNullException(nameof(tickets));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    private bool StreamingEnabled => _options.CurrentValue.Feature.Streaming;
    private string CurrentUserId => _options.CurrentValue.Soulseek.Username ?? string.Empty;

    /// <summary>Stream content by ID. Auth: ?ticket= (no range support) or normal (authenticated read/write or administrator user). Single byte-range only; multi-range returns 400.</summary>
    [HttpGet("{contentId}")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(FileStreamResult), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    [ProducesResponseType(429)]
    public IActionResult Get([FromRoute] string contentId, CancellationToken ct)
    {
        if (!StreamingEnabled) return NotFound();

        contentId = contentId?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(contentId))
        {
            return BadRequest("ContentId is required.");
        }

        // Reject multi-range before any File/range handling
        var rangeHeader = Request.Headers.Range.FirstOrDefault();
        if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.IndexOf(',') >= 0)
            return BadRequest("Multiple byte ranges are not supported.");

        // A new browser tab cannot send the Authorization header, so the search Stream action hands it a
        // short-lived ticket bound to this content id and to the user who requested it.
        StreamTicketClaims? ticketClaims = null;
        var ticket = Request.Query["ticket"].FirstOrDefault()?.Trim();
        if (!string.IsNullOrEmpty(ticket))
        {
            ticketClaims = _tickets.Validate(ticket, contentId);
            if (ticketClaims == null) return Unauthorized();
        }
        else
        {
            if (User?.Identity?.IsAuthenticated != true) return Unauthorized();
            if (User?.IsInRole(Role.ReadWrite.ToString()) != true &&
                User?.IsInRole(Role.Administrator.ToString()) != true)
            {
                return Forbid();
            }
        }

        var resolved = _locator.Resolve(contentId, ct);
        if (resolved == null) return NotFound();

        var limiterKey = ticketClaims?.OwnerKey ?? "user:" + GetAuthenticatedOwnerKey();
        if (!_limiter.TryAcquire(limiterKey, NormalUserMaxConcurrentStreams))
            return StatusCode(429, "Too many concurrent streams.");

        Stream? stream = null;
        var limiterAcquired = true;
        try
        {
#pragma warning disable CA2000 // Ownership is transferred to ReleaseOnDisposeStream/FileResult on success and disposed in finally on failure.
            stream = new FileStream(resolved.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            Stream? ownedStream = stream;
            var wrapped = new ReleaseOnDisposeStream(ownedStream, () => _limiter.Release(limiterKey));
#pragma warning restore CA2000
            ownedStream = null;
            stream = null;
            limiterAcquired = false;
            if (ticketClaims != null)
            {
                // Same as mesh and peer preview streams: one full response, so no later Range request
                // has to outlive the two-minute ticket.
                Response.Headers.CacheControl = "no-store";
                Response.Headers.AcceptRanges = "none";
            }

            return File(wrapped, resolved.ContentType, enableRangeProcessing: ticketClaims == null);
        }
        catch (IOException)
        {
            if (limiterAcquired)
            {
                _limiter.Release(limiterKey);
                limiterAcquired = false;
            }

            return NotFound();
        }
        catch
        {
            if (limiterAcquired)
            {
                _limiter.Release(limiterKey);
                limiterAcquired = false;
            }

            throw;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private string GetAuthenticatedOwnerKey()
    {
        return User.FindFirstValue(ClaimTypes.Name) ?? CurrentUserId;
    }
}
