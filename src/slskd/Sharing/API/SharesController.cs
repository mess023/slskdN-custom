// <copyright file="SharesController.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Sharing.API;

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using slskd.Common.Security;
using slskd.Core.Security;
using slskd.Sharing;
using Soulseek;

/// <summary>Share-grant CRUD, token, and manifest. "Shares" = grants of a collection to a user/group. Requires Feature.CollectionsSharing (or Streaming for manifest with token).</summary>
[ApiController]
[ApiVersion("0")]
[Route("api/v{version:apiVersion}/share-grants")]
[ValidateCsrfForCookiesOnly]
[Produces("application/json")]
[Consumes("application/json")]
public class SharesController : ControllerBase
{
    private static readonly TimeSpan MaxShareTokenLifetime = TimeSpan.FromDays(30);

    private readonly ISharingService _sharing;
    private readonly IShareTokenService _tokens;
    private readonly ILogger<SharesController> _log;
    private readonly IOptionsMonitor<slskd.Options> _options;
    private readonly ISoulseekClient? _soulseekClient;
    private readonly ShareGrantAnnouncementService? _announcementService;

    public SharesController(ISharingService sharing, IShareTokenService tokens, ILogger<SharesController> log, IOptionsMonitor<slskd.Options> options, ISoulseekClient? soulseekClient = null, ShareGrantAnnouncementService? announcementService = null)
    {
        _sharing = sharing;
        _tokens = tokens;
        _log = log;
        _options = options;
        _soulseekClient = soulseekClient;
        _announcementService = announcementService;
    }

    private string? GetCurrentUserId() => AuthenticatedWebUserId.Resolve(User);

    private bool CollectionsEnabled => _options.CurrentValue.Feature.CollectionsSharing;

    [HttpGet]
    [Authorize(Policy = AuthPolicy.Any)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(List<ShareGrant>), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        if (!CollectionsEnabled) return NotFound();
        var currentUserId = GetCurrentUserId();
        if (currentUserId is null) return Forbid();

        var list = await _sharing.GetShareGrantsAccessibleByUserAsync(currentUserId, ct);
        return Ok(list);
    }

    /// <summary>
    /// Gets share grants for a collection owned by the current user. This is the "outgoing shares" view (owner perspective).
    /// </summary>
    [HttpGet("by-collection/{collectionId}")]
    [Authorize(Policy = AuthPolicy.Any)]
    [ProducesResponseType(typeof(List<ShareGrant>), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetByCollection([FromRoute] Guid collectionId, CancellationToken ct)
    {
        if (!CollectionsEnabled) return NotFound();
        var currentUserId = GetCurrentUserId();
        if (currentUserId is null) return Forbid();
        var c = await _sharing.GetCollectionAsync(collectionId, ct);
        if (c == null || c.OwnerUserId != currentUserId) return NotFound();
        var list = await _sharing.GetShareGrantsByCollectionAsync(collectionId, ct);
        return Ok(list.ToList());
    }

    [HttpGet("{id}")]
    [Authorize(Policy = AuthPolicy.Any)]
    [ProducesResponseType(typeof(ShareGrant), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Get([FromRoute] Guid id, CancellationToken ct)
    {
        if (!CollectionsEnabled) return NotFound();
        var currentUserId = GetCurrentUserId();
        if (currentUserId is null) return Forbid();
        var g = await _sharing.GetAccessibleShareGrantAsync(id, currentUserId, ct);
        if (g == null) return NotFound();
        return Ok(g);
    }

    [HttpPost]
    [Authorize(Policy = AuthPolicy.Any, Roles = AuthRole.ReadWriteOrAdministrator)]
    [ProducesResponseType(typeof(ShareGrant), 201)]
    [ProducesResponseType(400)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Create([FromBody, Required] CreateShareGrantRequest req, CancellationToken ct)
    {
        if (!CollectionsEnabled) return NotFound();
        if (req == null)
            return BadRequest(new Microsoft.AspNetCore.Mvc.ProblemDetails { Status = 400, Title = "Request is required.", Detail = "Request is required." });
        if (req.CollectionId == default)
            return BadRequest(new Microsoft.AspNetCore.Mvc.ProblemDetails { Status = 400, Title = "CollectionId is required.", Detail = "CollectionId is required." });
        if (string.IsNullOrWhiteSpace(req.AudienceType) || string.IsNullOrWhiteSpace(req.AudienceId))
            return BadRequest(new Microsoft.AspNetCore.Mvc.ProblemDetails { Status = 400, Title = "AudienceType and AudienceId are required.", Detail = "AudienceType and AudienceId are required." });
        var currentUserId = GetCurrentUserId();
        if (currentUserId is null) return Forbid();
        var c = await _sharing.GetCollectionAsync(req.CollectionId, ct);
        if (c == null || c.OwnerUserId != currentUserId) return NotFound();
        var g = new ShareGrant
        {
            CollectionId = req.CollectionId,
            AudienceType = req.AudienceType.Trim(),
            AudienceId = req.AudienceId.Trim(),
            AudiencePeerId = string.IsNullOrWhiteSpace(req.AudiencePeerId) ? null : req.AudiencePeerId.Trim(),
            AllowStream = req.AllowStream,
            AllowDownload = req.AllowDownload,
            AllowReshare = req.AllowReshare,
            ExpiryUtc = req.ExpiryUtc,
            MaxConcurrentStreams = req.MaxConcurrentStreams <= 0 ? 1 : req.MaxConcurrentStreams,
            MaxBitrateKbps = req.MaxBitrateKbps,
        };
        var created = await _sharing.CreateShareGrantAsync(g, ct);

        // Best-effort cross-node discovery: announce incoming share to recipients via PM with token + owner endpoint
        if (_soulseekClient == null)
        {
            _log.LogWarning("[ShareGrantAnnounce] Soulseek client not available; cannot announce share {ShareId}", created.Id);
        }

        _ = TaskObservation.Observe(
            Task.Run(async () =>
            {
                try
                {
                    await AnnounceShareGrantAsync(created, currentUserId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "[ShareGrantAnnounce] Announcement task failed for share {ShareId}", created.Id);
                }
            }, CancellationToken.None),
            ex => _log.LogWarning(ex, "[ShareGrantAnnounce] Unobserved announcement task failure for share {ShareId}", created.Id));

        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }

    private async Task AnnounceShareGrantAsync(ShareGrant created, string ownerUserId, CancellationToken ct)
    {
        if (_soulseekClient == null) return;

        var configuredEndpoint = _options.CurrentValue.Sharing.ExternalEndpoint;
        var ownerEndpoint = string.IsNullOrWhiteSpace(configuredEndpoint)
            ? null
            : configuredEndpoint.TrimEnd('/');

        var token = await _sharing.CreateTokenAsync(created.Id, TimeSpan.FromDays(7), ct).ConfigureAwait(false);
        var collection = await _sharing.GetCollectionAsync(created.CollectionId, ct).ConfigureAwait(false);
        var items = await _sharing.GetCollectionItemsAsync(created.CollectionId, ct).ConfigureAwait(false);

        var recipients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.Equals(created.AudienceType, AudienceTypes.User, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(created.AudienceId)) recipients.Add(created.AudienceId);
        }
        else if (string.Equals(created.AudienceType, AudienceTypes.ShareGroup, StringComparison.OrdinalIgnoreCase))
        {
            if (Guid.TryParse(created.AudienceId, out var groupId))
            {
                var members = await _sharing.GetShareGroupMembersAsync(groupId, ct).ConfigureAwait(false);
                foreach (var m in members.Where(x => !string.IsNullOrWhiteSpace(x)))
                {
                    recipients.Add(m);
                }
            }
        }

        recipients.Remove(ownerUserId);

        if (recipients.Count == 0)
        {
            _log.LogInformation("[ShareGrantAnnounce] No recipients for share {ShareId}", created.Id);
            return;
        }

        if (ownerEndpoint == null)
        {
            _log.LogWarning("[ShareGrantAnnounce] Sharing.ExternalEndpoint is not configured; the share announcement will not include an owner endpoint");
        }

        foreach (var recipient in recipients)
        {
            var msg = new ShareGrantAnnouncement
            {
                ShareGrantId = created.Id,
                CollectionId = created.CollectionId,
                CollectionTitle = collection?.Title,
                CollectionDescription = collection?.Description,
                CollectionType = collection?.Type,
                OwnerUserId = ownerUserId,
                OwnerEndpoint = ownerEndpoint,
                Token = token,
                RecipientUserId = recipient,
                AllowStream = created.AllowStream,
                AllowDownload = created.AllowDownload,
                AllowReshare = created.AllowReshare,
                ExpiryUtc = created.ExpiryUtc,
                MaxConcurrentStreams = created.MaxConcurrentStreams,
                MaxBitrateKbps = created.MaxBitrateKbps,
                Items = items.Select(i => new ShareGrantAnnouncementItem
                {
                    Ordinal = i.Ordinal,
                    ContentId = i.ContentId,
                    MediaKind = i.MediaKind,
                }).ToList(),
            };

            var payload = JsonSerializer.Serialize(msg);
            try
            {
                await _soulseekClient.SendPrivateMessageAsync(recipient, $"SHAREGRANT:{payload}").ConfigureAwait(false);
                _log?.LogInformation("[ShareGrantAnnounce] Sent SHAREGRANT {ShareId} to {Recipient}", created.Id, recipient);
            }
            catch (Exception ex)
            {
                _log?.LogWarning(ex, "[ShareGrantAnnounce] Failed to send SHAREGRANT {ShareId} to {Recipient}", created.Id, recipient);
            }
        }
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthPolicy.Any, Roles = AuthRole.ReadWriteOrAdministrator)]
    [ProducesResponseType(200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Update([FromRoute] Guid id, [FromBody, Required] UpdateShareGrantRequest req, CancellationToken ct)
    {
        if (!CollectionsEnabled) return NotFound();
        if (req == null) return BadRequest();
        var currentUserId = GetCurrentUserId();
        if (currentUserId is null) return Forbid();
        var g = await _sharing.GetShareGrantAsync(id, ct);
        if (g == null) return NotFound();
        var c = await _sharing.GetCollectionAsync(g.CollectionId, ct);
        if (c == null || c.OwnerUserId != currentUserId) return NotFound();
        if (req.AllowStream != null) g.AllowStream = req.AllowStream.Value;
        if (req.AllowDownload != null) g.AllowDownload = req.AllowDownload.Value;
        if (req.AllowReshare != null) g.AllowReshare = req.AllowReshare.Value;
        if (req.ExpiryUtc != null) g.ExpiryUtc = req.ExpiryUtc;
        if (req.MaxConcurrentStreams != null) g.MaxConcurrentStreams = req.MaxConcurrentStreams.Value <= 0 ? 1 : req.MaxConcurrentStreams.Value;
        if (req.MaxBitrateKbps != null) g.MaxBitrateKbps = req.MaxBitrateKbps;
        await _sharing.UpdateShareGrantAsync(g, ct);
        return Ok(g);
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthPolicy.Any, Roles = AuthRole.ReadWriteOrAdministrator)]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Delete([FromRoute] Guid id, CancellationToken ct)
    {
        if (!CollectionsEnabled) return NotFound();
        var currentUserId = GetCurrentUserId();
        if (currentUserId is null) return Forbid();
        var g = await _sharing.GetShareGrantAsync(id, ct);
        if (g == null) return NotFound();
        var c = await _sharing.GetCollectionAsync(g.CollectionId, ct);
        if (c == null || c.OwnerUserId != currentUserId) return NotFound();
        await _sharing.DeleteShareGrantAsync(id, ct);
        return NoContent();
    }

    /// <summary>Ingest a share-grant announcement directly (E2E only).</summary>
    [HttpPost("announce")]
    [Authorize(Policy = AuthPolicy.Any, Roles = AuthRole.ReadWriteOrAdministrator)]
    [ProducesResponseType(200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Announce([FromBody] ShareGrantAnnouncement req, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("SLSKDN_E2E_SHARE_ANNOUNCE") != "1")
        {
            return NotFound();
        }

        if (!CollectionsEnabled) return NotFound();
        if (_announcementService == null) return StatusCode(500, "Announcement service not available.");
        if (req == null) return BadRequest("Announcement request is required.");
        var currentUserId = GetCurrentUserId();
        if (currentUserId is null) return Forbid();
        req.RecipientUserId = req.RecipientUserId?.Trim();
        req.OwnerUserId = req.OwnerUserId?.Trim();
        req.OwnerEndpoint = req.OwnerEndpoint?.Trim();
        req.Token = req.Token?.Trim();

        if (req.ShareGrantId == Guid.Empty || req.CollectionId == Guid.Empty || string.IsNullOrWhiteSpace(req.RecipientUserId))
        {
            return BadRequest("ShareGrantId, CollectionId, and RecipientUserId are required.");
        }

        await _announcementService.IngestForWebAccountAsync(req, currentUserId, ct).ConfigureAwait(false);
        return Ok();
    }

    /// <summary>Create a share token for this grant. Caller must own the collection. Requires Sharing:TokenSigningKey.</summary>
    [HttpPost("{id}/token")]
    [Authorize(Policy = AuthPolicy.Any, Roles = AuthRole.ReadWriteOrAdministrator)]
    [ProducesResponseType(typeof(TokenResponse), 200)]
    [ProducesResponseType(400)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> CreateToken([FromRoute] Guid id, [FromBody] CreateTokenRequest req, CancellationToken ct)
    {
        if (!CollectionsEnabled) return NotFound();
        req ??= new CreateTokenRequest();
        var currentUserId = GetCurrentUserId();
        if (currentUserId is null) return Forbid();
        var g = await _sharing.GetShareGrantAsync(id, ct);
        if (g == null) return NotFound();
        var c = await _sharing.GetCollectionAsync(g.CollectionId, ct);
        if (c == null || c.OwnerUserId != currentUserId) return NotFound();
        var expiresIn = req.ExpiresInSeconds.HasValue && req.ExpiresInSeconds.Value > 0
            ? TimeSpan.FromSeconds(req.ExpiresInSeconds.Value)
            : TimeSpan.FromHours(24);
        if (expiresIn > MaxShareTokenLifetime)
        {
            return BadRequest($"Token lifetime cannot exceed {(int)MaxShareTokenLifetime.TotalDays} days.");
        }

        try
        {
            var token = await _sharing.CreateTokenAsync(id, expiresIn, ct);
            return Ok(new TokenResponse { Token = token, ExpiresInSeconds = (int)expiresIn.TotalSeconds });
        }
        catch (InvalidOperationException)
        {
            return BadRequest("Token signing is not configured (Sharing:TokenSigningKey).");
        }
    }

    /// <summary>Get manifest. Auth: normal (requires Authorize) or ?token= or Authorization: Bearer.</summary>
    [HttpGet("{id}/manifest")]
    [ProducesResponseType(typeof(ShareManifestDto), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetManifest([FromRoute] Guid id, [FromQuery] string? token, CancellationToken ct)
    {
        var collectionsOrStreaming = CollectionsEnabled || _options.CurrentValue.Feature.Streaming;
        if (!collectionsOrStreaming) return NotFound();

        string? tokenForStream = string.IsNullOrWhiteSpace(token) ? null : token.Trim();

        // Prefer a share token passed in a header so the secret stays out of the URL (and therefore out of
        // browser history, proxy logs, and our access logs). The web UI uses the dedicated X-Share-Token
        // header (its axios client overwrites Authorization with the session JWT); non-UI clients may use
        // Authorization: Bearer share:<token>. The mandatory share: prefix disambiguates a share token from
        // a JWT so a JWT is never treated as a share token.
        if (tokenForStream is null)
        {
            var xShareToken = Request.Headers["X-Share-Token"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(xShareToken))
            {
                tokenForStream = xShareToken.Trim();
            }
            else
            {
                var authHeader = Request.Headers.Authorization.FirstOrDefault();
                if (authHeader != null && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    var value = authHeader.Substring("Bearer ".Length).Trim();
                    if (value.StartsWith("share:", StringComparison.OrdinalIgnoreCase))
                    {
                        var headerToken = value.Substring("share:".Length).Trim();
                        tokenForStream = string.IsNullOrEmpty(headerToken) ? null : headerToken;
                    }
                }
            }
        }

        // IMPORTANT: The web UI uses a JWT in the Authorization header. Share tokens may also be passed via query (?token=)
        // or (for non-UI clients) via Authorization: Bearer share:<share-token>. We must not treat a JWT as a share token.
        if (!string.IsNullOrEmpty(tokenForStream))
        {
            var claims = await _tokens.ValidateAsync(tokenForStream, ct);
            if (claims == null) return Unauthorized();
            if (!SecurityUtils.ConstantTimeEquals(claims.ShareId, id.ToString())) return NotFound();
            var m = await _sharing.GetManifestAsync(id, tokenForStream, null, ct);
            if (m == null) return NotFound();
            return Ok(m);
        }

        // If no query token was provided, do NOT attempt to interpret Authorization: Bearer <jwt> as a share token.
        // Authenticated users should use their normal JWT to access manifests for shares they can see.
        if (User?.Identity?.IsAuthenticated != true)
            return Unauthorized();
        var currentUserId = GetCurrentUserId();
        if (currentUserId is null) return Forbid();
        var m2 = await _sharing.GetManifestAsync(id, null, currentUserId, ct);
        if (m2 == null) return NotFound();
        return Ok(m2);
    }
}

public class CreateShareGrantRequest
{
    [Required]
    public Guid CollectionId { get; set; }

    [Required]
    public string? AudienceType { get; set; }

    [Required]
    public string? AudienceId { get; set; }

    /// <summary>Contact PeerId when AudienceType is User and audience is Contact-based (Identity &amp; Friends).</summary>
    public string? AudiencePeerId { get; set; }
    public bool AllowStream { get; set; } = true;
    public bool AllowDownload { get; set; } = true;
    public bool AllowReshare { get; set; }
    public DateTime? ExpiryUtc { get; set; }
    public int MaxConcurrentStreams { get; set; } = 1;
    public int? MaxBitrateKbps { get; set; }
}

public class UpdateShareGrantRequest
{
    public bool? AllowStream { get; set; }
    public bool? AllowDownload { get; set; }
    public bool? AllowReshare { get; set; }
    public DateTime? ExpiryUtc { get; set; }
    public int? MaxConcurrentStreams { get; set; }
    public int? MaxBitrateKbps { get; set; }
}

public class CreateTokenRequest { public int? ExpiresInSeconds { get; set; } }
public class TokenResponse { public string Token { get; set; } = string.Empty; public int ExpiresInSeconds { get; set; } }
