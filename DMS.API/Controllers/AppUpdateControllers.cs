using System.Reflection;
using DMS.API.AppUpdates;
using DMS.API.Auth;
using DMS.Data.EF.Context;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DMS.API.Controllers;

/// <summary>Upload form of a vessel app release (the zip of the folder made by publish.bat nosvc).</summary>
public sealed class AppReleaseUploadForm
{
    public string Version { get; set; } = "";
    public string? Notes { get; set; }
    public IFormFile? Package { get; set; }
}

public sealed class AppReleaseOfferRequest
{
    /// <summary>True: every vessel (now and later). False: only <see cref="VesselIds"/>.</summary>
    public bool AllVessels { get; set; }
    public List<int>? VesselIds { get; set; }
}

/// <summary>
/// Office: the vessel app versions (Vessel sync > App updates). Everyone can see them; only an administrator
/// uploads a version, offers it to vessels or withdraws it. Nothing is installed from here: a vessel downloads the
/// changed files during its sync and someone on board clicks "Install now".
/// </summary>
[Route("api/AppReleases")]
public class AppReleasesController : DmsControllerBase
{
    /// <summary>Largest package upload (the zip of the whole vessel app).</summary>
    private const long MaxPackageBytes = 500L * 1024 * 1024;

    private readonly AppReleaseStore _store;
    private readonly ILogger<AppReleasesController> _logger;

    public AppReleasesController(GeneralContext db, ILogger<AppReleasesController> logger)
    {
        _store = new AppReleaseStore(db);
        _logger = logger;
    }

    private const string NotInstalled = "Vessel app updates are not set up in the office database (run Database/040_VesselAppUpdates.sql).";

    /// <summary>GET api/AppReleases: the uploaded versions and, per vessel, the version it runs and how its update is going.</summary>
    [HttpGet]
    public async Task<IActionResult> Get()
    {
        if (!await _store.IsInstalledAsync()) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = NotInstalled });
        return Ok(new
        {
            CanManage = IsAdmin,
            Releases = await _store.ListReleasesAsync(),
            Vessels = await _store.VesselStatusAsync(),
        });
    }

    /// <summary>POST api/AppReleases (multipart: version, notes, package = the zip): stores a new version. Not offered to any vessel yet.</summary>
    [HttpPost]
    [RequestSizeLimit(MaxPackageBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxPackageBytes)]
    public async Task<IActionResult> Upload([FromForm] AppReleaseUploadForm form)
    {
        if (!IsAdmin) return StatusCode(StatusCodes.Status403Forbidden, new { message = "Only an administrator can upload a vessel app version." });
        if (!await _store.IsInstalledAsync()) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = NotInstalled });
        if (form.Package == null || form.Package.Length == 0) return BadRequest(new { message = "Choose the zip of the vessel app package." });

        await using var stream = form.Package.OpenReadStream();
        var (result, error) = await _store.AddReleaseAsync(form.Version, form.Notes, stream, Me.UserId);
        if (error != null) return BadRequest(new { message = error });

        _logger.LogInformation("Vessel app {Version} uploaded by {User}: {Files} files, {New} new", result!.Version, Me.UserId,
            result.FileCount, result.NewFiles);
        return Ok(result);
    }

    /// <summary>POST api/AppReleases/{id}/Offer: which vessels may download and install this version.</summary>
    [HttpPost("{id:int}/Offer")]
    public async Task<IActionResult> Offer(int id, [FromBody] AppReleaseOfferRequest request)
    {
        if (!IsAdmin) return StatusCode(StatusCodes.Status403Forbidden, new { message = "Only an administrator can offer a vessel app version." });
        var error = await _store.OfferAsync(id, request.AllVessels, request.VesselIds ?? new List<int>(), Me.UserId);
        return error == null ? Ok() : BadRequest(new { message = error });
    }

    /// <summary>POST api/AppReleases/{id}/Disable: vessels stop downloading it (one already installed stays).</summary>
    [HttpPost("{id:int}/Disable")]
    public async Task<IActionResult> Disable(int id) => await SetDisabled(id, true);

    /// <summary>POST api/AppReleases/{id}/Enable: offered again.</summary>
    [HttpPost("{id:int}/Enable")]
    public async Task<IActionResult> Enable(int id) => await SetDisabled(id, false);

    private async Task<IActionResult> SetDisabled(int id, bool disabled)
    {
        if (!IsAdmin) return StatusCode(StatusCodes.Status403Forbidden, new { message = "Only an administrator can change a vessel app version." });
        var error = await _store.SetDisabledAsync(id, disabled);
        return error == null ? Ok() : BadRequest(new { message = error });
    }
}

/// <summary>What a vessel reports about its update.</summary>
public sealed class AppUpdateStatusReport
{
    public int? ReleaseId { get; set; }
    public string? Version { get; set; }
    public string Status { get; set; } = "";
    public string? Message { get; set; }
}

/// <summary>
/// Called by the ship servers with their sync key (like api/Sync): is there a newer app version for me, its files
/// (only the ones the ship asks for: those that differ from its own), and how the update went.
/// </summary>
[Route("api/Sync/App")]
[ApiController]
[AllowAnonymous]
[VesselKey]
public class SyncAppController : ControllerBase
{
    private readonly AppReleaseStore _store;

    public SyncAppController(GeneralContext db) => _store = new AppReleaseStore(db);

    private int VesselId => VesselKeyAttribute.VesselIdOf(HttpContext);

    private static readonly string OfficeVersion =
        typeof(SyncAppController).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(SyncAppController).Assembly.GetName().Version?.ToString() ?? "";

    /// <summary>
    /// GET api/Sync/Ping: "is the office there for me?" for the ship's Sync page. Answers only with a valid sync key
    /// (401 otherwise), so the ship also learns whether its key is accepted; says whether the office database answers.
    /// </summary>
    [HttpGet("~/api/Sync/Ping")]
    public async Task<IActionResult> Ping([FromServices] GeneralContext db, CancellationToken ct)
    {
        bool databaseOk;
        try
        {
            databaseOk = await db.Database.CanConnectAsync(ct);
        }
        catch
        {
            databaseOk = false;
        }
        return Ok(new { ServerTimeUtc = DateTime.UtcNow, DatabaseOk = databaseOk, OfficeVersion, VesselId });
    }

    /// <summary>GET api/Sync/App/Offer?current=1.3.0: the newer version offered to this vessel with its file list; 204 when there is none.</summary>
    [HttpGet("Offer")]
    public async Task<IActionResult> Offer([FromQuery] string? current)
    {
        if (!await _store.IsInstalledAsync()) return NoContent();
        var offer = await _store.GetOfferAsync(VesselId, current);
        return offer == null ? NoContent() : Ok(offer);
    }

    /// <summary>GET api/Sync/App/File/{sha256}: one file, gzip-compressed; only files of a version offered to this vessel.</summary>
    [HttpGet("File/{hash}")]
    public async Task<IActionResult> GetFile(string hash)
    {
        var bytes = await _store.GetFileAsync(VesselId, hash);
        return bytes == null ? NotFound() : File(bytes, "application/gzip", hash + ".gz");
    }

    /// <summary>POST api/Sync/App/Status: Downloading, Ready, Installing, Installed, RolledBack or Failed (shown at the office).</summary>
    [HttpPost("Status")]
    public async Task<IActionResult> Status([FromBody] AppUpdateStatusReport report)
    {
        if (!AppReleaseStore.Statuses.Contains(report.Status)) return BadRequest("Unknown status.");
        if (!await _store.IsInstalledAsync()) return NoContent();
        await _store.SetVesselStatusAsync(VesselId, report.ReleaseId, report.Version, report.Status, report.Message);
        return NoContent();
    }
}
