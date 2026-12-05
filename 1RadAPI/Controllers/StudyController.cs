using _1Rad.Application.Interfaces;
using _1Rad.Domain.Constants;
using _1Rad.Domain.Entities;
using _1RadAPI.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace _1RadAPI.Controllers
{
    // Module gating is per-ACTION here, not class-level: RIS-only centers may
    // attach and view non-DICOM documents (PDF/JPG) on a visit, so the generic
    // upload/asset endpoints stay open and enforce a file-type rule instead
    // (RequireDicomCapabilityAsync), while the DICOM-only surfaces (manifest,
    // viewer, per-instance upload) carry [RequiresModule(PACS)].
    [Route("api/v1/[controller]")]
    [ApiController]
    [Microsoft.AspNetCore.Authorization.Authorize]
    public class StudyController : ControllerBase
    {
        private readonly IApplicationDbContext _context;
        private readonly IBlobService _blobService;
        private readonly IUserContext _userContext;
        private readonly IDicomExtractionQueue _extractionQueue;
        private readonly IDicomExtractionService _extractionService;
        private readonly IConfiguration _configuration;
        private readonly IModuleEntitlementService _modules;
        private readonly IStorageMeteringService _storage;
        private readonly IAssetUrlSigner _signer;
        private readonly IStudyMatchingService _matching;
        private readonly IStudyShareTokenService _shareTokens;

        public StudyController(
            IApplicationDbContext context,
            IBlobService blobService,
            IUserContext userContext,
            IDicomExtractionQueue extractionQueue,
            IDicomExtractionService extractionService,
            IConfiguration configuration,
            IModuleEntitlementService modules,
            IStorageMeteringService storage,
            IAssetUrlSigner signer,
            IStudyMatchingService matching,
            IStudyShareTokenService shareTokens)
        {
            _context = context;
            _blobService = blobService;
            _userContext = userContext;
            _extractionQueue = extractionQueue;
            _extractionService = extractionService;
            _configuration = configuration;
            _modules = modules;
            _storage = storage;
            _signer = signer;
            _matching = matching;
            _shareTokens = shareTokens;
        }

        // Container holding PHI (DICOM). Reads of it require a capability: a
        // valid signature OR an authenticated, tenant-entitled Bearer.
        private const string PhiContainer = "dicom-files";

        // Containers whose blobs are intentionally public (clinic branding shown
        // on the unauthenticated patient-tracking page) and may be proxied with
        // no credentials. NOT PHI.
        private static readonly string[] OpenProxyContainers = { "prescriptions" };

        // How long a signed read URL stays valid. Long enough to outlast a
        // reporting/viewing session (the manifest is re-fetched per page load,
        // minting fresh signatures), short enough that a leaked URL expires.
        private TimeSpan SignedUrlTtl =>
            TimeSpan.FromHours(_configuration.GetValue("AssetProxy:SignedUrlTtlHours", 8));

        // Wraps a dicom-files blob URL as a signed, absolute proxy URL the
        // browser can fetch with no Bearer (the signature is the capability;
        // see <see cref="IAssetUrlSigner"/>).
        //
        // NOTE: currently UNUSED. The read seams emit ToCdn() Front Door URLs
        // (Posture A — security via the storage firewall that locks the blob to
        // Front Door). This helper + the proxy's signature branch are retained
        // as the ready-made hook for Posture B (Front Door token auth): point it
        // at the CDN host instead of the API and align the HMAC with Front Door.
        // See docs/PACS_PRIVATE_CONTAINER_RUNBOOK.md.
        private string? SignedProxyUrl(string? blobUrl)
        {
            if (string.IsNullOrEmpty(blobUrl)) return blobUrl;
            var (exp, sig) = _signer.Sign(blobUrl, SignedUrlTtl);
            var baseUrl = $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
            return $"{baseUrl}/api/v1/Study/proxy-asset" +
                   $"?url={Uri.EscapeDataString(blobUrl)}&exp={exp}&sig={Uri.EscapeDataString(sig)}";
        }

        // First path segment of a blob URL = the container name.
        private static string ContainerOf(string url)
        {
            try
            {
                var segs = new Uri(url).AbsolutePath.TrimStart('/').Split('/', 2);
                return segs.Length > 0 ? segs[0] : string.Empty;
            }
            catch { return string.Empty; }
        }

        // True if a present Bearer belongs to a user entitled to the blob's
        // hospital. dicom-files blob paths are "/{container}/{hospitalId:N}/...",
        // so the hospital is the segment after the container.
        private bool IsBearerEntitledToBlob(string url)
        {
            if (User?.Identity?.IsAuthenticated != true) return false;
            try
            {
                var segs = new Uri(url).AbsolutePath.TrimStart('/').Split('/');
                if (segs.Length < 2 || !Guid.TryParse(segs[1], out var hid)) return false;
                return hid == _userContext.HospitalId || _userContext.AuthorizedHospitalIds.Contains(hid);
            }
            catch { return false; }
        }

        // File extensions that imply DICOM content and therefore the PACS
        // module: raw instances and whole-study ZIPs. PDF/JPG/PNG documents
        // are allowed in every SKU (RIS-only "attach report scan" flow).
        private static readonly string[] DicomExtensions = { ".zip", ".dcm", ".dicom" };

        // Imaging (vs. visit-document) file types — these get an ImagingStudy
        // aggregate row. "instances" is the per-instance bridge upload.
        private static bool IsImagingFileType(string? fileType)
        {
            var t = (fileType ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
            return t is "zip" or "dcm" or "dicom" or "instances";
        }

        // Storage quota gate (Phase 3): over-quota centers can't ingest NEW
        // DICOM — returns the 403 to send, or null when there's headroom.
        // Viewing existing studies is never blocked by quota.
        private async Task<IActionResult?> RequireStorageHeadroomAsync(Guid hospitalId)
        {
            if (!await _storage.IsOverQuotaAsync(hospitalId)) return null;
            var usage = await _storage.GetUsageAsync(hospitalId);
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                success = false,
                error = $"Storage quota exceeded ({usage.UsedBytes / (1024.0 * 1024 * 1024):F1} GB used of {usage.IncludedStorageGb} GB included). New DICOM uploads are blocked — free up space or upgrade the plan. Existing studies remain viewable.",
                errorCode = "STORAGE_QUOTA_EXCEEDED",
            });
        }

        // Hard per-upload size cap (single asset). Shared by the token-time
        // pre-check (advisory — it only sees the client-declared FileSize) and
        // the complete-time re-check (authoritative — the verified blob size),
        // so both stay in lockstep.
        private const long MaxUploadBytes = 1_073_741_824L; // 1 GB

        /// <summary>
        /// Authoritative post-upload size + quota enforcement. The token-time
        /// checks run on the client-declared FileSize, and the presigned PUT
        /// binds neither Content-Length nor the quota — so a client that
        /// under-declares can stage an arbitrarily large blob and sail past
        /// both gates. Re-validate the VERIFIED byte count here before we
        /// commit a row that references it. Returns null when allowed, else the
        /// error to return; the caller deletes the offending blob so it can't
        /// linger unreferenced (and uncounted) in storage.
        /// </summary>
        /// <param name="previouslyCountedBytes">Bytes already metered for this
        /// asset (a re-upload's existing StorageBytes is already in UsedBytes;
        /// net it out so an idempotent re-complete of the same blob doesn't
        /// double-count and falsely trip the quota).</param>
        private async Task<IActionResult?> EnforceVerifiedSizeAsync(
            Guid hospitalId, long actualBytes, long previouslyCountedBytes,
            CancellationToken ct = default)
        {
            if (actualBytes > MaxUploadBytes)
                return BadRequest(new
                {
                    success = false,
                    error = $"File too large. Maximum allowed is {MaxUploadBytes / (1024 * 1024)} MB. The uploaded blob is {actualBytes / (1024.0 * 1024):F0} MB.",
                    errorCode = "FILE_TOO_LARGE",
                });

            var usage = await _storage.GetUsageAsync(hospitalId, ct);
            if (usage.IncludedBytes is long cap)
            {
                var projected = usage.UsedBytes - previouslyCountedBytes + actualBytes;
                if (projected > cap)
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        success = false,
                        error = $"Storage quota exceeded — this upload would put the center over its {usage.IncludedStorageGb} GB allowance. Free up space or upgrade the plan; existing studies remain viewable.",
                        errorCode = "STORAGE_QUOTA_EXCEEDED",
                    });
            }
            return null;
        }

        // Best-effort cleanup of a blob we've decided not to reference (e.g. it
        // failed the verified-size/quota gate). Swallows failures: an orphaned
        // blob isn't metered (no StudyAsset row points at it) and a later sweep
        // can reclaim it, so a transient delete error must not fail the request.
        private async Task TryDeleteBlobAsync(string blobPath, string containerName)
        {
            try { await _blobService.DeleteBlobByNameAsync(blobPath, containerName); }
            catch { /* best-effort */ }
        }

        // Shared "bind the verified blob to a StudyAsset row" step for an
        // APPOINTMENT. Used by /upload-complete (single PUT) AND the merged
        // multipart finalize — so a multipart upload skips a whole extra
        // client→API round-trip (it binds in the same call that assembles the
        // object). Caller has already tenant-validated the blob path and fetched
        // the VERIFIED size. Returns Ok(asset), or the size/quota 4xx (after
        // deleting the offending blob).
        private async Task<IActionResult> FinalizeAppointmentUploadAsync(
            Appointment appointment, Guid assetId, Guid? appointmentServiceId,
            string blobPath, string containerName, string fileName, long actualBytes, string source)
        {
            // Idempotent: existing asset (retry / double-tap) → update in place.
            var asset = await _context.StudyAssets
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(a => a.Id == assetId);

            var sizeBlock = await EnforceVerifiedSizeAsync(appointment.HospitalId, actualBytes, asset?.StorageBytes ?? 0);
            if (sizeBlock != null)
            {
                await TryDeleteBlobAsync(blobPath, containerName);
                return sizeBlock;
            }

            var cleanName = Path.GetFileName(fileName);
            var extension = Path.GetExtension(cleanName).ToLower().TrimStart('.');
            // Canonical read URL on OUR account — never a client-echoed URL.
            var readUrl = _blobService.GetBlobReadUrl(blobPath, containerName);

            if (asset == null)
            {
                asset = new StudyAsset
                {
                    Id = assetId,
                    AppointmentId = appointment.AppointmentId,
                    AppointmentServiceId = appointmentServiceId,
                    BlobUrl = readUrl,
                    FileName = cleanName,
                    FileType = string.IsNullOrEmpty(extension) ? "bin" : extension,
                    UploadedAt = DateTime.UtcNow,
                    HospitalId = appointment.HospitalId,
                };
                _context.StudyAssets.Add(asset);
            }
            else
            {
                asset.BlobUrl = readUrl;
                asset.UploadedAt = DateTime.UtcNow;
                if (appointmentServiceId.HasValue)
                    asset.AppointmentServiceId = appointmentServiceId;
            }

            asset.StorageBytes = actualBytes;
            _storage.Invalidate(appointment.HospitalId);

            if (appointment.Status != "SCANNED" && appointment.Status != "REPORTED")
                appointment.Status = "IN_PROGRESS";

            if (NeedsExtraction(asset.FileType))
                asset.ExtractionStatus = "Queued";

            if (IsImagingFileType(asset.FileType))
                EnsureImagingStudy(asset, appointment, source, directlyViewable: !NeedsExtraction(asset.FileType));

            await _context.SaveChangesAsync(default);

            if (asset.ExtractionStatus == "Queued")
                _extractionQueue.Enqueue(asset.Id);

            return Ok(new { success = true, data = asset });
        }

        // Study-owned sibling of FinalizeAppointmentUploadAsync.
        private async Task<IActionResult> FinalizeStudyUploadAsync(
            ImagingStudy study, Guid assetId, string blobPath, string containerName, string fileName, long actualBytes)
        {
            var asset = await _context.StudyAssets
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(a => a.Id == assetId);

            var sizeBlock = await EnforceVerifiedSizeAsync(study.HospitalId, actualBytes, asset?.StorageBytes ?? 0);
            if (sizeBlock != null)
            {
                await TryDeleteBlobAsync(blobPath, containerName);
                return sizeBlock;
            }

            var cleanName = Path.GetFileName(fileName);
            var extension = Path.GetExtension(cleanName).ToLower().TrimStart('.');
            var readUrl = _blobService.GetBlobReadUrl(blobPath, containerName);

            if (asset == null)
            {
                asset = new StudyAsset
                {
                    Id = assetId,
                    ImagingStudyId = study.Id,
                    AppointmentId = null,
                    BlobUrl = readUrl,
                    FileName = cleanName,
                    FileType = string.IsNullOrEmpty(extension) ? "bin" : extension,
                    UploadedAt = DateTime.UtcNow,
                    HospitalId = study.HospitalId,
                };
                _context.StudyAssets.Add(asset);
            }
            else
            {
                asset.BlobUrl = readUrl;
                asset.UploadedAt = DateTime.UtcNow;
                asset.ImagingStudyId = study.Id;
            }

            asset.StorageBytes = actualBytes;
            _storage.Invalidate(study.HospitalId);

            if (NeedsExtraction(asset.FileType))
                asset.ExtractionStatus = "Queued";

            if (IsImagingFileType(asset.FileType)
                && !NeedsExtraction(asset.FileType)
                && study.Status == ImagingStudyStatus.Received)
            {
                study.Status = ImagingStudyStatus.Ready;
                study.ReadyAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync(default);

            if (asset.ExtractionStatus == "Queued")
                _extractionQueue.Enqueue(asset.Id);

            return Ok(new { success = true, data = asset });
        }

        // Phase 1 of the RIS/PACS split: every DICOM-bearing asset belongs to
        // an ImagingStudy aggregate. Re-uploads keep the asset's existing
        // study; otherwise one is created seeded from the appointment —
        // extraction later refines it with the real DICOM tags
        // (StudyInstanceUID, modality, description) and flips its Status.
        // `directlyViewable` = single .dcm files that skip extraction.
        private void EnsureImagingStudy(StudyAsset asset, Appointment appointment, string source, bool directlyViewable)
        {
            if (asset.ImagingStudyId != null) return;
            var study = new ImagingStudy
            {
                Id = Guid.NewGuid(),
                HospitalId = appointment.HospitalId,
                PatientId = appointment.PatientId,
                PatientName = appointment.PatientName,
                Modality = appointment.Modality,
                StudyDate = appointment.DateTime,
                Status = directlyViewable ? ImagingStudyStatus.Ready : ImagingStudyStatus.Received,
                ReadyAt = directlyViewable ? DateTime.UtcNow : null,
                Source = source,
                AppointmentId = appointment.AppointmentId,
                AppointmentServiceId = asset.AppointmentServiceId,
            };
            _context.ImagingStudies.Add(study);
            asset.ImagingStudyId = study.Id;
        }

        // Returns null when the upload is allowed; otherwise the 403 to return.
        // DICOM-typed files require the PACS module on the active center.
        private async Task<IActionResult?> RequireDicomCapabilityAsync(string fileName)
        {
            var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
            if (!DicomExtensions.Contains(ext)) return null;
            if (await _modules.HasModuleAsync(_userContext.HospitalId, ModuleConstants.Pacs))
                return null;
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                success = false,
                error = "DICOM upload requires the PACS module, which is not part of this center's subscription. Only document attachments (PDF/JPG/PNG) are available on a RIS-only plan.",
                errorCode = "MODULE_NOT_ENABLED",
                module = ModuleConstants.Pacs,
            });
        }

        // Tenant guard for the upload paths. Those endpoints deliberately load
        // the appointment with IgnoreQueryFilters() — in a multi-hospital group
        // the active center (UserContext.HospitalId) can legitimately differ
        // from the appointment's center — which also disables the global
        // HospitalId isolation filter. Without this check any authenticated
        // user could attach assets to ANY hospital's appointment by guessing an
        // id. Allow the caller's own active center, or any group center carried
        // in the token's "hubs" claim. Returns null when allowed, else the 403.
        private IActionResult? EnsureHospitalAccess(Guid hospitalId)
        {
            if (hospitalId == _userContext.HospitalId) return null;
            if (_userContext.AuthorizedHospitalIds.Contains(hospitalId)) return null;
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                success = false,
                error = "This appointment belongs to a center you are not authorized to access.",
                errorCode = "HOSPITAL_FORBIDDEN",
            });
        }

        // S3's hard ceiling on parts per multipart upload.
        private const int MaxMultipartParts = 10_000;

        // Tenant guard for the path-based multipart endpoints. Every blob path we
        // mint is "{hospitalId:N}/..." (appointment OR study flow), so entitling
        // on that leading GUID lets one pair of endpoints serve both without
        // re-deriving ownership from an appointment/study row. Returns null when
        // allowed, else the 400/403 to return.
        private IActionResult? EnsureBlobPathTenant(string? blobPath)
        {
            if (string.IsNullOrWhiteSpace(blobPath))
                return BadRequest(new { success = false, error = "BlobPath is required." });
            var seg0 = blobPath.Replace('\\', '/').TrimStart('/').Split('/', 2)[0];
            if (!Guid.TryParse(seg0, out var hid))
                return BadRequest(new { success = false, error = "BlobPath is not in the expected '{hospitalId}/...' layout." });
            return EnsureHospitalAccess(hid);
        }

        /// <summary>
        /// Rewrites an Azure Blob URL to go through the CDN / Front Door
        /// endpoint configured in <c>AzureBlobStorage:CdnBaseUrl</c>
        /// (e.g. https://cdn.1rad.app or https://1rad-dicom.azurefd.net).
        ///
        /// DICOM slices are immutable and SAS-free on read, so Front Door
        /// caches them at the edge: the second-and-later access to any slice
        /// is a ~20 ms edge hit instead of a round trip to Blob in a single
        /// region. We only rewrite the host — the path (/{container}/{blob})
        /// is preserved, and Front Door's route maps it 1:1 to the origin.
        ///
        /// When the setting is empty the original Blob URL is returned
        /// unchanged, so the CDN is an opt-in toggle with zero-redeploy
        /// rollback (clear the App Setting and every URL reverts to Blob).
        /// </summary>
        // Extract the blob path (everything after "/{container}/") from a full
        // blob URL, so we can existence-check a staged instance from its
        // PublicReadUrl. Returns null if the URL can't be parsed.
        private static string? BlobPathFromUrl(string url, string container)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            try
            {
                var abs = new Uri(url).AbsolutePath.TrimStart('/'); // "{container}/{path}"
                var prefix = container + "/";
                return abs.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    ? abs.Substring(prefix.Length)
                    : abs;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Resolves the Front Door base URL from configuration, tolerant of how
        /// the App Setting is keyed. Azure App Service injects settings as env
        /// vars: on Windows a "AzureBlobStorage:CdnBaseUrl" colon key binds, but
        /// on LINUX/containers nested keys MUST use "__" (double underscore) —
        /// a literal ":" setting simply doesn't bind there and the lookup returns
        /// null, so every slice silently bypasses Front Door. We read all the
        /// plausible forms so the setting works regardless of platform/keying.
        /// </summary>
        public static string? ResolveCdnBaseUrl(IConfiguration config)
        {
            string? Pick(params string?[] vals) =>
                vals.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            return Pick(
                config["AzureBlobStorage:CdnBaseUrl"],
                config["AzureBlobStorage__CdnBaseUrl"],
                config["CdnBaseUrl"],
                Environment.GetEnvironmentVariable("AzureBlobStorage__CdnBaseUrl"),
                Environment.GetEnvironmentVariable("AzureBlobStorage:CdnBaseUrl"),
                Environment.GetEnvironmentVariable("CdnBaseUrl"));
        }

        private string? ToCdn(string? blobUrl)
        {
            if (string.IsNullOrEmpty(blobUrl)) return blobUrl;
            var cdnBase = ResolveCdnBaseUrl(_configuration);
            if (string.IsNullOrWhiteSpace(cdnBase))
            {
                // No CDN. On the object-storage (MinIO/S3/E2E) backend the buckets
                // are PRIVATE, so a raw blob URL isn't browser-readable. Two modes:
                //   • DirectReads=true (default): a short-lived presigned GET URL so
                //     the browser downloads STRAIGHT from object storage (no API hop)
                //     — best for remote stores like E2E; supports native byte-range.
                //     Needs the bucket's CORS to allow the SPA origin.
                //   • DirectReads=false: stream through the signed proxy-asset
                //     endpoint (same-origin, private) — better for local MinIO.
                // The manifest is re-fetched per page load, so URLs stay fresh.
                if (string.Equals(_configuration["Storage:Provider"], "Minio", StringComparison.OrdinalIgnoreCase))
                {
                    return _configuration.GetValue("Storage:DirectReads", true)
                        ? _blobService.GeneratePresignedReadUrl(blobUrl, SignedUrlTtl)
                        : (SignedProxyUrl(blobUrl) ?? blobUrl);
                }
                return blobUrl;
            }
            // Tolerate scheme-less configuration ("myfd.azurefd.net"). Without
            // a scheme the emitted URL is RELATIVE — the browser resolves it
            // against the SPA origin and gets index.html instead of DICOM
            // bytes (the viewer then fails with "DICM prefix not found").
            if (!cdnBase.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !cdnBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                cdnBase = "https://" + cdnBase;
            }
            try
            {
                var u = new Uri(blobUrl);
                // Only rewrite OUR blob hosts — leave anything else (already a
                // CDN URL, external, or relative) untouched.
                if (!u.Host.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase))
                    return blobUrl;
                return $"{cdnBase.TrimEnd('/')}{u.AbsolutePath}";
            }
            catch
            {
                return blobUrl;
            }
        }

        // Frame-blob derivation lives in DicomExtractionService (its owner). The
        // delete loop above calls it via this alias so both stay in lock-step.
        private static string? FrameUrlFromSlice(string? sliceBlobUrl)
            => _1Rad.Infrastructure.Services.DicomExtractionService.FrameUrlFromSlice(sliceBlobUrl);

        /// <summary>
        /// Pulls the raw `frameUrl` (blob URL) out of a slice's metadata JSON for
        /// the byte-range progressive path. Returns null if absent (legacy slice
        /// with no streamable frame) so the viewer falls back to the .dcm.
        /// </summary>
        private static string? ExtractFrameUrl(string? metadataJson) => ExtractMetaUrl(metadataJson, "frameUrl");
        private static string? ExtractPreviewUrl(string? metadataJson) => ExtractMetaUrl(metadataJson, "previewUrl");

        private static string? ExtractMetaUrl(string? metadataJson, string key)
        {
            if (string.IsNullOrWhiteSpace(metadataJson)) return null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(metadataJson);
                return doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
                    ? v.GetString()
                    : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// SAS lifetime scaled to file size. A near-1 GB upload on a slow
        /// (low-bandwidth) link can outlive a fixed 30-min SAS and fail
        /// mid-transfer. Base 30 min + headroom (~4 MB/min pessimistic), capped
        /// at 6h. The token is Write-only on a single blob path, so the longer
        /// lifetime's exposure is limited to that one blob.
        /// </summary>
        private static TimeSpan SasValidityFor(long fileSizeBytes)
        {
            var mb = Math.Max(0, fileSizeBytes) / 1_048_576.0;
            var minutes = Math.Clamp(30 + mb / 4.0, 30, 360);
            return TimeSpan.FromMinutes(minutes);
        }

        /// <summary>
        /// Returns the slice metadata JSON with the raw `frameUrl` removed (the
        /// manifest exposes a CDN-rewritten copy separately). Keeps the pixel
        /// module the wadors metadata provider needs.
        /// </summary>
        private static string? StripFrameUrl(string? metadataJson)
        {
            if (string.IsNullOrWhiteSpace(metadataJson)) return metadataJson;
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(metadataJson);
                if (node is System.Text.Json.Nodes.JsonObject obj)
                {
                    var changed = false;
                    // Both raw blob URLs are re-exposed CDN-rewritten on the slice
                    // object; strip them from the metadata copy (a raw blob URL in
                    // the payload is a Front-Door-bypass footgun).
                    if (obj.Remove("frameUrl")) changed = true;
                    if (obj.Remove("previewUrl")) changed = true;
                    if (changed) return obj.ToJsonString();
                }
                return metadataJson;
            }
            catch
            {
                return metadataJson;
            }
        }

        [HttpGet("{appointmentId}/assets")]
        public async Task<IActionResult> GetStudyAssets(string appointmentId)
        {
            Guid.TryParse(appointmentId, out var guidId);

            var assets = await _context.StudyAssets
                .Where(a => (guidId != Guid.Empty && a.AppointmentId == guidId) || a.Appointment.DisplayId == appointmentId)
                .OrderByDescending(a => a.UploadedAt)
                .ToListAsync();

            return Ok(assets);
        }

        /// <summary>
        /// Option C manifest endpoint. Returns the per-slice URL list for an
        /// appointment, grouped by series. The viewer uses this to load slices
        /// individually instead of downloading + unzipping the whole ZIP.
        ///
        /// Lazy extraction: if an asset hasn't been extracted yet (legacy ZIPs
        /// from before this feature, or extraction still in flight), we kick
        /// off extraction synchronously for the first viewer hit so subsequent
        /// hits are instant. The response then includes a 202-style
        /// <c>extracting: true</c> flag for assets the frontend should fall
        /// back to ZIP-load for.
        /// </summary>
        [HttpGet("{appointmentId}/manifest")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> GetManifest(string appointmentId, CancellationToken cancellationToken)
        {
            Guid.TryParse(appointmentId, out var guidId);

            var appointment = await _context.Appointments
                .FirstOrDefaultAsync(a => (guidId != Guid.Empty && a.AppointmentId == guidId) || a.DisplayId == appointmentId, cancellationToken);
            if (appointment == null)
                return NotFound(new { success = false, error = "Appointment not found." });

            var assets = await _context.StudyAssets
                .Where(a => a.AppointmentId == appointment.AppointmentId)
                .OrderByDescending(a => a.UploadedAt)
                .ToListAsync(cancellationToken);

            if (assets.Count == 0)
                return Ok(new { success = true, data = new { appointmentId = appointment.AppointmentId, assets = Array.Empty<object>() } });

            // Lazy fallback: legacy uploads from before their type became
            // extraction-eligible (ZIPs without a status; single DCMs that
            // were passthrough) — ENQUEUE for the background worker instead of
            // extracting inline. Blocking this request meant the first viewer
            // open of a legacy study could hang for minutes; the frontend
            // already polls and renders a "processing" state.
            var lazyAppointment = assets.Where(NeedsLazyExtraction).ToList();
            if (lazyAppointment.Count > 0)
            {
                foreach (var a in lazyAppointment) a.ExtractionStatus = "Queued";
                await _context.SaveChangesAsync(cancellationToken);
                foreach (var a in lazyAppointment) _extractionQueue.Enqueue(a.Id);
            }

            // Reload with slices included for the manifest DTOs. AsNoTracking:
            // this query is a pure read for serialization (never mutated), so
            // skipping EF change-tracking avoids tracking hundreds of slice
            // entities + their MetadataJson on every viewer open.
            assets = await _context.StudyAssets
                .Where(a => a.AppointmentId == appointment.AppointmentId)
                .Include(a => a.Slices)
                .AsNoTracking()
                .OrderByDescending(a => a.UploadedAt)
                .ToListAsync(cancellationToken);

            var assetDtos = BuildManifestAssetDtos(assets);

            return Ok(new
            {
                success = true,
                data = new
                {
                    appointmentId = appointment.AppointmentId,
                    patientName = appointment.PatientName,
                    modality = appointment.Modality,
                    studyDate = appointment.DateTime,
                    assets = assetDtos,
                },
            });
        }

        /// <summary>
        /// Manifest keyed by ImagingStudy (Phase 1 of the RIS/PACS split) —
        /// the appointment-free entry point PACS-only surfaces will use. Same
        /// payload shape as the by-appointment manifest, so the viewer's
        /// loader is shared; appointment fields are null for unlinked studies.
        /// </summary>
        [HttpGet("by-study/{imagingStudyId:guid}/manifest")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> GetManifestByStudy(Guid imagingStudyId, CancellationToken cancellationToken)
        {
            var study = await _context.ImagingStudies
                .FirstOrDefaultAsync(st => st.Id == imagingStudyId, cancellationToken);
            if (study == null)
                return NotFound(new { success = false, error = "Imaging study not found." });

            // Lightweight tracked pass for the lazy-extraction fallback only —
            // NeedsLazyExtraction reads FileType/ExtractionStatus, not slices, so
            // this query skips the heavy .Include(Slices). NON-BLOCKING: enqueue
            // for the worker; the frontend polls and shows "processing" until
            // slices are ready.
            var statusAssets = await _context.StudyAssets
                .Where(a => a.ImagingStudyId == study.Id)
                .ToListAsync(cancellationToken);
            var lazyStudy = statusAssets.Where(NeedsLazyExtraction).ToList();
            if (lazyStudy.Count > 0)
            {
                foreach (var a in lazyStudy) a.ExtractionStatus = "Queued";
                await _context.SaveChangesAsync(cancellationToken);
                foreach (var a in lazyStudy) _extractionQueue.Enqueue(a.Id);
            }

            // Read-only reload WITH slices for the DTOs. AsNoTracking skips
            // change-tracking hundreds of slice entities (pure waste — the
            // manifest is serialized, never mutated). Reflects the "Queued"
            // status just persisted above.
            var assets = await _context.StudyAssets
                .Where(a => a.ImagingStudyId == study.Id)
                .Include(a => a.Slices)
                .AsNoTracking()
                .OrderByDescending(a => a.UploadedAt)
                .ToListAsync(cancellationToken);

            return Ok(new
            {
                success = true,
                data = new
                {
                    imagingStudyId = study.Id,
                    studyInstanceUID = study.StudyInstanceUID,
                    status = study.Status,
                    appointmentId = study.AppointmentId,
                    patientName = study.PatientName,
                    modality = study.Modality,
                    studyDate = study.StudyDate,
                    studyDescription = study.StudyDescription,
                    assets = BuildManifestAssetDtos(assets),
                },
            });
        }

        /// <summary>
        /// Lightweight extraction-status poll — the viewer hits this every few
        /// seconds while a study is processing. The full manifest (all slice
        /// rows + metadata JSON) is only fetched once something is actually
        /// ready; previously the poll re-ran the heavy manifest query each tick.
        /// </summary>
        [HttpGet("by-study/{imagingStudyId:guid}/extraction-status")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> GetExtractionStatusByStudy(Guid imagingStudyId, CancellationToken cancellationToken)
        {
            var study = await _context.ImagingStudies
                .AsNoTracking()
                .Where(st => st.Id == imagingStudyId)
                .Select(st => new { st.Id, st.Status })
                .FirstOrDefaultAsync(cancellationToken);
            if (study == null)
                return NotFound(new { success = false, error = "Imaging study not found." });

            // Live progress (phase + slices done/total/percent) is read straight
            // from the row, so it's correct no matter which instance is doing the
            // extraction (durable, multi-instance).
            var assets = await _context.StudyAssets
                .AsNoTracking()
                .Where(a => a.ImagingStudyId == imagingStudyId)
                .Select(a => new
                {
                    assetId = a.Id, fileName = a.FileName, fileType = a.FileType,
                    extractionStatus = a.ExtractionStatus,
                    phase     = a.ExtractionPhase,
                    processed = a.ExtractionProcessedSlices,
                    total     = a.ExtractionTotalSlices,
                    percent   = a.ExtractionTotalSlices > 0
                        ? (int)Math.Round(100.0 * a.ExtractionProcessedSlices / a.ExtractionTotalSlices)
                        : 0,
                })
                .ToListAsync(cancellationToken);

            return Ok(new { success = true, data = new { status = study.Status, assets } });
        }

        // ── Secure share links ──────────────────────────────────────────────
        /// <summary>
        /// Mint a 24-hour secret link to share a study with an external doctor.
        /// The token is HMAC-signed (stateless) and carries the study id + expiry.
        /// Tenant-scoped: the study must belong to the caller's centre.
        /// </summary>
        [HttpPost("studies/{studyId:guid}/share")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> CreateShareLink(Guid studyId)
        {
            // Global query filter ⇒ only the caller's-tenant study resolves.
            var study = await _context.ImagingStudies.FirstOrDefaultAsync(s => s.Id == studyId);
            if (study == null)
                return NotFound(new { success = false, error = "Imaging study not found." });

            var ttl = TimeSpan.FromHours(24);
            var token = _shareTokens.Issue(study.Id, ttl);
            var expiresAt = DateTimeOffset.UtcNow.Add(ttl);
            return Ok(new { success = true, data = new { token, expiresAt, ttlHours = 24 } });
        }

        // ── Stored share links (Dec 2026) ───────────────────────────────────
        // A stored link can be listed, stopped, given a 4-digit code, last
        // longer than a day, and carry the signed report with the pictures.
        // Its secret starts with "s_" so the public endpoint can tell it from
        // the older stateless token; only a hash of the secret is stored.
        private const string StoredSharePrefix = "s_";
        private const int MaxSharePinFailures = 5;

        private static string Sha256Hex(string value)
        {
            var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        private static string SharePinHash(Guid shareId, string pin) => Sha256Hex($"{shareId:N}:{pin}");

        private static object ShareDto(StudyShare sh, DateTime nowUtc) => new
        {
            id = sh.Id,
            purpose = sh.Purpose,
            recipientName = sh.RecipientName,
            recipientMobile = sh.RecipientMobile,
            includeReport = sh.IncludeReport,
            includePictures = sh.IncludePictures,
            includeHistory = sh.IncludeHistory,
            hasPin = sh.PinHash != null,
            pinLocked = sh.FailedPinCount >= MaxSharePinFailures,
            expiresAt = sh.ExpiresAt,
            createdAt = sh.CreatedAt,
            firstOpenedAt = sh.FirstOpenedAt,
            lastOpenedAt = sh.LastOpenedAt,
            openCount = sh.OpenCount,
            completedAt = sh.CompletedAt,
            active = sh.RevokedAt == null && (sh.ExpiresAt == null || sh.ExpiresAt > nowUtc),
        };

        /// <summary>
        /// Create a stored share link. Returns the link secret (and the 4-digit
        /// code, when asked for) ONCE; neither can be read back later.
        /// </summary>
        [HttpPost("studies/{studyId:guid}/shares")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> CreateStoredShare(Guid studyId, [FromBody] StudyShareCreateRequest request)
        {
            request ??= new StudyShareCreateRequest();
            var study = await _context.ImagingStudies.FirstOrDefaultAsync(s => s.Id == studyId);
            if (study == null)
                return NotFound(new { success = false, error = "Imaging study not found." });

            var purpose = (request.Purpose ?? StudySharePurpose.Anyone).Trim().ToUpperInvariant();
            if (!StudySharePurpose.All.Contains(purpose))
                return BadRequest(new { success = false, error = "Unknown purpose." });

            var includeReport = purpose != StudySharePurpose.Outside && (request.IncludeReport ?? true);
            var includePictures = purpose == StudySharePurpose.Outside || (request.IncludePictures ?? true);
            if (!includeReport && !includePictures)
                return BadRequest(new { success = false, error = "Choose the report, the pictures, or both." });

            // 0 = until stopped. Anything else is clamped to between one hour and 90 days.
            DateTime? expiresAt = null;
            var hours = request.ExpiresInHours ?? 24 * 7;
            if (hours > 0) expiresAt = DateTime.UtcNow.AddHours(Math.Clamp(hours, 1, 24 * 90));

            var secret = StoredSharePrefix + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var share = new StudyShare
            {
                HospitalId = study.HospitalId,
                ImagingStudyId = study.Id,
                TokenHash = Sha256Hex(secret),
                Purpose = purpose,
                RecipientName = string.IsNullOrWhiteSpace(request.RecipientName) ? null : request.RecipientName.Trim()[..Math.Min(120, request.RecipientName.Trim().Length)],
                RecipientMobile = string.IsNullOrWhiteSpace(request.RecipientMobile) ? null : new string(request.RecipientMobile.Where(c => char.IsDigit(c) || c == '+').Take(20).ToArray()),
                IncludeReport = includeReport,
                IncludePictures = includePictures,
                IncludeHistory = purpose == StudySharePurpose.Outside && (request.IncludeHistory ?? true),
                ExpiresAt = expiresAt,
                CreatedByUserId = _userContext.UserId,
            };

            // A link that lets someone write and sign a report always has a code, and says who it is for.
            if (purpose == StudySharePurpose.Outside && string.IsNullOrWhiteSpace(share.RecipientName))
                return BadRequest(new { success = false, error = "Write the name of the doctor who will report." });

            string? pin = null;
            if (request.RequirePin == true || purpose == StudySharePurpose.Outside)
            {
                pin = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 10000).ToString("D4");
                share.PinHash = SharePinHash(share.Id, pin);
            }

            _context.StudyShares.Add(share);
            await _context.SaveChangesAsync(default);

            return Ok(new { success = true, data = new { token = secret, pin, share = ShareDto(share, DateTime.UtcNow) } });
        }

        /// <summary>Who can see this study now: its share links that are neither stopped nor ended.</summary>
        [HttpGet("studies/{studyId:guid}/shares")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> ListStoredShares(Guid studyId, CancellationToken cancellationToken)
        {
            var now = DateTime.UtcNow;
            var rows = await _context.StudyShares
                .AsNoTracking()
                .Where(sh => sh.ImagingStudyId == studyId && sh.RevokedAt == null && (sh.ExpiresAt == null || sh.ExpiresAt > now))
                .OrderByDescending(sh => sh.CreatedAt)
                .Take(50)
                .ToListAsync(cancellationToken);
            return Ok(new { success = true, data = rows.Select(sh => ShareDto(sh, now)).ToList() });
        }

        /// <summary>Stop a share link at once. Stopping twice is fine.</summary>
        [HttpDelete("shares/{shareId:guid}")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> StopStoredShare(Guid shareId)
        {
            var share = await _context.StudyShares.FirstOrDefaultAsync(sh => sh.Id == shareId);
            if (share == null)
                return NotFound(new { success = false, error = "Share link not found." });
            if (share.RevokedAt == null)
            {
                share.RevokedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync(default);
            }
            return Ok(new { success = true });
        }

        /// <summary>
        /// Resolve a stored link's secret for the public endpoint. Returns an
        /// error result when the link is unknown, stopped, ended, or its code is
        /// missing or wrong; otherwise the share row (tracked, so the open can
        /// be recorded).
        /// </summary>
        private async Task<(StudyShare? share, IActionResult? error)> ResolveStoredShareAsync(string token, CancellationToken cancellationToken)
        {
            var hash = Sha256Hex(token);
            var share = await _context.StudyShares
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(sh => sh.TokenHash == hash, cancellationToken);
            if (share == null || share.RevokedAt != null)
                return (null, NotFound(new { success = false, code = "SHARE_INVALID", error = "This share link is not valid." }));
            if (share.ExpiresAt != null && share.ExpiresAt <= DateTime.UtcNow)
                return (null, StatusCode(StatusCodes.Status410Gone, new { success = false, code = "SHARE_EXPIRED", error = "This share link has expired." }));

            if (share.PinHash != null)
            {
                if (share.FailedPinCount >= MaxSharePinFailures)
                    return (null, StatusCode(StatusCodes.Status423Locked, new { success = false, code = "SHARE_PIN_LOCKED", error = "Too many wrong codes. Ask the centre for a new link." }));
                // 403, not 401: the web app treats 401 as "your login ended" and would send the visitor to the sign-in page.
                var pin = Request.Headers["X-Share-Pin"].ToString().Trim();
                if (string.IsNullOrEmpty(pin))
                    return (null, StatusCode(StatusCodes.Status403Forbidden, new { success = false, code = "SHARE_PIN_REQUIRED", error = "Enter the 4-digit code." }));
                var presented = System.Text.Encoding.ASCII.GetBytes(SharePinHash(share.Id, pin));
                var expected = System.Text.Encoding.ASCII.GetBytes(share.PinHash);
                if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(presented, expected))
                {
                    share.FailedPinCount += 1;
                    try { await _context.SaveChangesAsync(cancellationToken); } catch { /* the refusal below still stands */ }
                    return (null, StatusCode(StatusCodes.Status403Forbidden, new { success = false, code = "SHARE_PIN_WRONG", error = "That code is not right.", triesLeft = Math.Max(0, MaxSharePinFailures - share.FailedPinCount) }));
                }
                share.FailedPinCount = 0;
            }
            return (share, null);
        }

        // ── Outside reporting: write and sign through the link ──────────────
        // Decision (Dec 2026): a report signed by the outside doctor is issued
        // directly, with no second sign-off at the centre. Who signed is the
        // person holding the link AND its 4-digit code, under the name and
        // registration number they type; all of it is written to the report's
        // audit chain. This is a weaker proof of identity than a staff
        // password sign-off, and the audit event says so ("via share link").
        private const int MaxOutsideReportChars = 400_000;

        private IQueryable<DiagnosticReport> ReportsForStudy(ImagingStudy study) =>
            _context.DiagnosticReports
                .IgnoreQueryFilters()
                .Where(r => r.HospitalId == study.HospitalId
                         && (r.ImagingStudyId == study.Id
                             || (study.AppointmentId != null && r.AppointmentId == study.AppointmentId
                                 && (study.AppointmentServiceId == null || r.AppointmentServiceId == null || r.AppointmentServiceId == study.AppointmentServiceId))));

        private static object OutsideReportDto(DiagnosticReport? r) => new
        {
            findings = r?.Findings ?? string.Empty,
            impression = r?.Impression ?? string.Empty,
            advice = r?.Advice ?? string.Empty,
            status = r?.Status ?? ReportStatuses.Draft,
            locked = r != null && ReportStatuses.IsLocked(r.Status),
            signerName = r?.SignerName,
            signerCredentials = r?.SignerCredentials,
            signedAt = r?.SignedAt,
            updatedAt = r?.UpdatedAt,
        };

        /// <summary>Resolve a link that allows writing: a live OUTSIDE share and its study.</summary>
        private async Task<(StudyShare? share, ImagingStudy? study, IActionResult? error)> ResolveOutsideShareAsync(string token, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(token) || !token.StartsWith(StoredSharePrefix, StringComparison.Ordinal))
                return (null, null, NotFound(new { success = false, code = "SHARE_INVALID", error = "This share link is not valid." }));
            var (share, shareError) = await ResolveStoredShareAsync(token, cancellationToken);
            if (shareError != null) return (null, null, shareError);
            if (share!.Purpose != StudySharePurpose.Outside)
                return (null, null, StatusCode(StatusCodes.Status403Forbidden, new { success = false, code = "SHARE_READ_ONLY", error = "This link is for viewing only." }));
            var study = await _context.ImagingStudies.IgnoreQueryFilters().FirstOrDefaultAsync(st => st.Id == share.ImagingStudyId, cancellationToken);
            if (study == null)
                return (null, null, NotFound(new { success = false, code = "SHARE_INVALID", error = "The shared study no longer exists." }));
            return (share, study, null);
        }

        /// <summary>The outside doctor's draft (or the signed report).</summary>
        [HttpGet("shared/{token}/report")]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public async Task<IActionResult> GetOutsideReport(string token, CancellationToken cancellationToken)
        {
            var (share, study, error) = await ResolveOutsideShareAsync(token, cancellationToken);
            if (error != null) return error;
            var report = await ReportsForStudy(study!).AsNoTracking().OrderBy(r => r.CreatedAt).FirstOrDefaultAsync(cancellationToken);
            return Ok(new { success = true, data = OutsideReportDto(report), canWrite = share!.CompletedAt == null && !(report != null && ReportStatuses.IsLocked(report.Status)) });
        }

        /// <summary>Save the outside doctor's draft. Always a draft; signing is a separate step.</summary>
        [HttpPut("shared/{token}/report")]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public async Task<IActionResult> SaveOutsideReport(string token, [FromBody] OutsideReportRequest request, CancellationToken cancellationToken)
        {
            var (share, study, error) = await ResolveOutsideShareAsync(token, cancellationToken);
            if (error != null) return error;
            request ??= new OutsideReportRequest();
            var findings = request.Findings ?? string.Empty;
            var impression = request.Impression ?? string.Empty;
            var advice = request.Advice ?? string.Empty;
            if (findings.Length + impression.Length + advice.Length > MaxOutsideReportChars)
                return BadRequest(new { success = false, error = "The report is too long to save." });
            if (share!.CompletedAt != null)
                return Conflict(new { success = false, code = "REPORT_LOCKED", error = "This report is already signed." });

            var report = await ReportsForStudy(study!).OrderBy(r => r.CreatedAt).FirstOrDefaultAsync(cancellationToken);
            if (report != null && ReportStatuses.IsLocked(report.Status))
                return Conflict(new { success = false, code = "REPORT_LOCKED", error = "This report is already signed." });

            if (report == null)
            {
                // A study linked to a visit keeps its report on the visit (and on the
                // test, when the visit has one test), exactly as a report written at the centre.
                Guid? serviceId = study!.AppointmentServiceId;
                if (study.AppointmentId != null && serviceId == null)
                {
                    var live = await _context.AppointmentServices.IgnoreQueryFilters()
                        .Where(sv => sv.AppointmentId == study.AppointmentId && sv.DeletedAt == null)
                        .Select(sv => sv.Id).ToListAsync(cancellationToken);
                    if (live.Count > 1)
                        return Conflict(new { success = false, code = "REPORT_NEEDS_TEST", error = "This visit has more than one test. Please ask the centre which one these pictures belong to." });
                    if (live.Count == 1) serviceId = live[0];
                }
                report = new DiagnosticReport
                {
                    Id = Guid.NewGuid(),
                    HospitalId = study.HospitalId,
                    AppointmentId = study.AppointmentId,
                    ImagingStudyId = study.AppointmentId == null ? (Guid?)study.Id : null,
                    AppointmentServiceId = study.AppointmentId == null ? null : serviceId,
                    // The report table needs a doctor on every row. Until the outside doctor signs
                    // (their name is kept in SignerName), the staff member who asked for the report
                    // stands as the responsible person at the centre. Without this the first save
                    // of a study that had no draft yet was refused by the database.
                    DoctorId = share.CreatedByUserId,
                    ReportingMode = "Narrative Editor",
                    CreatedAt = DateTime.UtcNow,
                };
                _context.DiagnosticReports.Add(report);
            }
            report.Findings = findings;
            report.Impression = impression;
            report.Advice = advice;
            report.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
            return Ok(new { success = true, data = OutsideReportDto(report) });
        }

        /// <summary>
        /// Sign the saved draft as Final. Mirrors FinalizeReportCommand (content
        /// hash, audit chain, visit and test moved to REPORTED) with the outside
        /// doctor's typed name and registration in place of a staff account.
        /// </summary>
        [HttpPost("shared/{token}/report/sign")]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public async Task<IActionResult> SignOutsideReport(string token, [FromBody] OutsideSignRequest request, CancellationToken cancellationToken)
        {
            var (share, study, error) = await ResolveOutsideShareAsync(token, cancellationToken);
            if (error != null) return error;
            var signerName = (request?.SignerName ?? string.Empty).Trim();
            var credentials = (request?.Credentials ?? string.Empty).Trim();
            if (signerName.Length < 3 || credentials.Length < 2)
                return BadRequest(new { success = false, error = "Write your name, and your qualification and registration number." });
            if (signerName.Length > 120) signerName = signerName[..120];
            if (credentials.Length > 160) credentials = credentials[..160];
            if (share!.CompletedAt != null)
                return Conflict(new { success = false, code = "REPORT_LOCKED", error = "This report is already signed." });

            var report = await ReportsForStudy(study!).OrderBy(r => r.CreatedAt).FirstOrDefaultAsync(cancellationToken);
            if (report == null)
                return BadRequest(new { success = false, error = "There is no saved report to sign yet." });
            if (ReportStatuses.IsLocked(report.Status))
                return Conflict(new { success = false, code = "REPORT_LOCKED", error = "This report is already signed." });
            if (string.IsNullOrWhiteSpace(report.Impression) && string.IsNullOrWhiteSpace(report.Findings))
                return BadRequest(new { success = false, error = "Write the findings or the impression before signing." });

            var nowUtc = DateTime.UtcNow;
            var contentHash = _1Rad.Application.Common.ReportHashing.HashContent(report.Findings, report.Impression, report.Advice);
            report.Status = ReportStatuses.Final;
            report.IsFinalized = true;
            report.FinalizedAt = nowUtc;
            report.SignedByUserId = null; // not a staff account
            report.SignerName = signerName;
            report.SignerCredentials = credentials;
            report.SignedAt = nowUtc;
            report.SignedContentHash = contentHash;
            report.UpdatedAt = nowUtc;

            var prevHash = await _context.ReportAuditEvents
                .IgnoreQueryFilters()
                .Where(e => e.ReportId == report.Id)
                .OrderByDescending(e => e.Timestamp)
                .Select(e => e.ContentHash)
                .FirstOrDefaultAsync(cancellationToken);
            _context.ReportAuditEvents.Add(new ReportAuditEvent
            {
                Id = Guid.NewGuid(),
                ReportId = report.Id,
                HospitalId = report.HospitalId,
                EventType = ReportAuditEventTypes.SignedFinal,
                ActorUserId = null,
                ActorName = $"{signerName} (outside doctor, via share link {share.Id:N}, mobile {share.RecipientMobile ?? "not given"})",
                Timestamp = nowUtc,
                ContentHash = contentHash,
                PreviousHash = prevHash,
            });

            // The visit and its test move to REPORTED, as when the centre signs.
            if (report.AppointmentId != null)
            {
                var appointment = await _context.Appointments.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(a => a.AppointmentId == report.AppointmentId, cancellationToken);
                if (appointment != null)
                {
                    var allReported = true;
                    if (report.AppointmentServiceId != null)
                    {
                        var services = await _context.AppointmentServices.IgnoreQueryFilters()
                            .Where(sv => sv.AppointmentId == appointment.AppointmentId && sv.DeletedAt == null)
                            .ToListAsync(cancellationToken);
                        var mine = services.FirstOrDefault(sv => sv.Id == report.AppointmentServiceId);
                        if (mine != null && mine.Status != "DELIVERED")
                        {
                            mine.Status = "REPORTED";
                            mine.ReportedAt ??= nowUtc;
                            mine.ScanCompletedAt ??= mine.ReportedAt;
                        }
                        var others = services.Where(sv => sv.Id != report.AppointmentServiceId).Select(sv => sv.Id).ToList();
                        if (others.Count > 0)
                        {
                            var done = await _context.DiagnosticReports.IgnoreQueryFilters()
                                .Where(r => r.AppointmentId == appointment.AppointmentId && r.AppointmentServiceId.HasValue
                                         && others.Contains(r.AppointmentServiceId.Value) && r.IsFinalized)
                                .CountAsync(cancellationToken);
                            allReported = done == others.Count;
                        }
                    }
                    if (allReported && appointment.Status != "DELIVERED") appointment.Status = "REPORTED";
                }
            }

            share.CompletedAt = nowUtc;
            share.ReportId = report.Id;
            await _context.SaveChangesAsync(cancellationToken);
            return Ok(new { success = true, data = OutsideReportDto(report) });
        }

        /// <summary>
        /// Public manifest for a shared study — no auth, gated entirely by the
        /// signed token. Returns 410 (SHARE_EXPIRED) once the 24h window passes
        /// so the share page can show the "expired" + upgrade message, or 404 for
        /// a tampered/invalid token.
        /// </summary>
        [HttpGet("shared/{token}/manifest")]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public async Task<IActionResult> GetSharedManifest(string token, CancellationToken cancellationToken)
        {
            // Stored links (secret starts with "s_") carry their own rules; the
            // older stateless 24-hour token keeps working exactly as before.
            StudyShare? share = null;
            Guid studyId;
            if (!string.IsNullOrEmpty(token) && token.StartsWith(StoredSharePrefix, StringComparison.Ordinal))
            {
                var (found, shareError) = await ResolveStoredShareAsync(token, cancellationToken);
                if (shareError != null) return shareError;
                share = found;
                studyId = share!.ImagingStudyId;
            }
            else
            {
                var (status, tokenStudyId, _) = _shareTokens.Validate(token);
                if (status == ShareTokenStatus.Invalid)
                    return NotFound(new { success = false, code = "SHARE_INVALID", error = "This share link is not valid." });
                if (status == ShareTokenStatus.Expired)
                    return StatusCode(StatusCodes.Status410Gone, new { success = false, code = "SHARE_EXPIRED", error = "This share link has expired." });
                studyId = tokenStudyId;
            }

            // Valid token → resolve across tenants (no auth context here).
            var study = await _context.ImagingStudies
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(st => st.Id == studyId, cancellationToken);
            if (study == null)
                return NotFound(new { success = false, code = "SHARE_INVALID", error = "The shared study no longer exists." });

            // A stored link may be report-only: then no picture addresses are handed out at all.
            var withPictures = share == null || share.IncludePictures;
            var assets = !withPictures
                ? new List<StudyAsset>()
                : await _context.StudyAssets
                    .IgnoreQueryFilters()
                    .Where(a => a.ImagingStudyId == study.Id)
                    .Include(a => a.Slices)
                    .OrderByDescending(a => a.UploadedAt)
                    .ToListAsync(cancellationToken);

            // What a stored link adds: the centre's name, the signed report, and
            // (for an outside reporting request) the history from the front desk.
            // Mobile numbers and addresses are never part of this answer.
            object? reportDto = null;
            string? history = null;
            string? referredBy = null;
            string? centreName = null;
            List<object> reportPictures = new();
            if (share != null)
            {
                centreName = await _context.Hospitals
                    .IgnoreQueryFilters()
                    .Where(h => h.HospitalId == study.HospitalId)
                    .Select(h => h.HospitalName)
                    .FirstOrDefaultAsync(cancellationToken);

                if (share.IncludeReport || share.Purpose == StudySharePurpose.Outside)
                {
                    var report = await _context.DiagnosticReports
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(r => r.HospitalId == study.HospitalId
                                 && (r.ImagingStudyId == study.Id
                                     || (study.AppointmentId != null && r.AppointmentId == study.AppointmentId
                                         && (study.AppointmentServiceId == null || r.AppointmentServiceId == null || r.AppointmentServiceId == study.AppointmentServiceId)))
                                 && (r.IsFinalized || r.Status == "Final" || r.Status == "Addended"))
                        .OrderByDescending(r => r.SignedAt ?? r.FinalizedAt)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (report != null)
                    {
                        // Structured (JSON) findings are not readable as a page; send the narrative kind only.
                        var findings = report.Findings ?? string.Empty;
                        reportDto = new
                        {
                            impression = report.Impression,
                            advice = report.Advice,
                            findingsHtml = findings.TrimStart().StartsWith("{") || findings.TrimStart().StartsWith("[") ? null : findings,
                            signerName = report.SignerName,
                            signerCredentials = report.SignerCredentials,
                            signedAt = report.SignedAt ?? report.FinalizedAt,
                            status = report.Status,
                        };
                    }
                }

                // The pictures printed in that signed report, with their captions and marks.
                // Only alongside the report, and never on a report-only link.
                if (reportDto != null && share.IncludePictures)
                {
                    var kept = await ReportPicturesForStudy(study)
                        .AsNoTracking()
                        .OrderBy(k => k.SortOrder).ThenBy(k => k.CreatedAt)
                        .Take(6)
                        .Select(k => new { k.Id, k.Note, k.MarksJson, k.PartKey })
                        .ToListAsync(cancellationToken);
                    reportPictures = kept.Select(k => (object)new { id = k.Id, caption = k.Note, marksJson = k.MarksJson, partKey = k.PartKey }).ToList();
                }

                if (study.AppointmentId != null && (share.IncludeHistory || share.Purpose == StudySharePurpose.Referrer))
                {
                    var visit = await _context.Appointments
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(a => a.AppointmentId == study.AppointmentId)
                        .Select(a => new { a.Notes, a.ReferredBy })
                        .FirstOrDefaultAsync(cancellationToken);
                    if (share.IncludeHistory) history = visit?.Notes;
                    referredBy = visit?.ReferredBy;
                }

                // Record the open. Never let bookkeeping stop someone seeing the study.
                try
                {
                    var now = DateTime.UtcNow;
                    share.FirstOpenedAt ??= now;
                    share.LastOpenedAt = now;
                    share.OpenCount += 1;
                    await _context.SaveChangesAsync(cancellationToken);
                }
                catch { /* viewing matters more than the counter */ }
            }

            return Ok(new
            {
                success = true,
                data = new
                {
                    imagingStudyId = study.Id,
                    studyInstanceUID = study.StudyInstanceUID,
                    status = study.Status,
                    patientName = study.PatientName,
                    modality = study.Modality,
                    studyDate = study.StudyDate,
                    studyDescription = study.StudyDescription,
                    assets = BuildManifestAssetDtos(assets),
                    // null for the older stateless links
                    share = share == null ? null : new
                    {
                        purpose = share.Purpose,
                        recipientName = share.RecipientName,
                        expiresAt = share.ExpiresAt,
                        includeReport = share.IncludeReport,
                        includePictures = share.IncludePictures,
                        // an outside doctor may write until they sign (or the centre signs first)
                        canWrite = share.Purpose == StudySharePurpose.Outside && share.CompletedAt == null && reportDto == null,
                        completedAt = share.CompletedAt,
                    },
                    centreName,
                    referredBy,
                    history,
                    report = reportDto,
                    reportPictures,
                },
            });
        }

        /// <summary>The pictures marked to print in the report of this study (its own, or its visit's).</summary>
        private IQueryable<ReportKeyImage> ReportPicturesForStudy(ImagingStudy study) =>
            _context.ReportKeyImages
                .IgnoreQueryFilters()
                .Where(k => k.HospitalId == study.HospitalId && k.InReport
                         && (k.ImagingStudyId == study.Id
                             || (study.AppointmentId != null && k.AppointmentId == study.AppointmentId
                                 && (study.AppointmentServiceId == null || k.AppointmentServiceId == study.AppointmentServiceId))));

        /// <summary>
        /// One picture of the shared report, as a JPEG. Same rules as the shared
        /// page itself: a live stored link (with its code when it has one) that
        /// includes pictures, and only a picture printed in that study's report.
        /// </summary>
        [HttpGet("shared/{token}/report-pictures/{id:guid}")]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public async Task<IActionResult> GetSharedReportPicture(string token, Guid id, [FromQuery] int size = 1200, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(token) || !token.StartsWith(StoredSharePrefix, StringComparison.Ordinal))
                return NotFound(new { success = false, code = "SHARE_INVALID", error = "This share link is not valid." });
            var (share, shareError) = await ResolveStoredShareAsync(token, cancellationToken);
            if (shareError != null) return shareError;
            if (!share!.IncludePictures)
                return NotFound(new { success = false, error = "This link does not include pictures." });
            var study = await _context.ImagingStudies.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(st => st.Id == share.ImagingStudyId, cancellationToken);
            if (study == null)
                return NotFound(new { success = false, code = "SHARE_INVALID", error = "The shared study no longer exists." });

            var key = await ReportPicturesForStudy(study).AsNoTracking().FirstOrDefaultAsync(k => k.Id == id, cancellationToken);
            if (key == null) return NotFound(new { success = false, error = "Picture not found." });

            // The same picture can be stored more than once; start with the copy it was kept from.
            var copies = await _context.StudySliceIndexes.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.HospitalId == study.HospitalId && s.SopInstanceUID == key.SopInstanceUid)
                .OrderByDescending(s => s.ExtractedAt)
                .Select(s => new { s.AssetId, s.BlobUrl })
                .Take(6)
                .ToListAsync(cancellationToken);
            var urls = copies
                .OrderByDescending(c => key.StudyAssetId != null && c.AssetId == key.StudyAssetId)
                .Select(c => c.BlobUrl)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct()
                .ToList();
            var renderer = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<IReportPictureRenderer>(HttpContext.RequestServices);
            var maxDim = Math.Clamp(size, 200, 2000);
            foreach (var url in urls)
            {
                var jpeg = await renderer.RenderAsync(url, key.FrameIndex ?? 0, maxDim, key.WindowCenter, key.WindowWidth, cancellationToken);
                if (jpeg != null)
                {
                    Response.Headers.CacheControl = "private, max-age=300";
                    return File(jpeg, "image/jpeg");
                }
            }
            return NotFound(new { success = false, error = "The picture could not be read." });
        }

        /// <summary>
        /// Re-queue extraction for a failed (or stuck) study — the "Retry"
        /// action on the worklist. Resets the study + its extractable assets to
        /// Queued and re-enqueues them. Tenant-scoped via the global filter.
        /// </summary>
        [HttpPost("studies/{studyId:guid}/reextract")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> ReextractStudy(Guid studyId)
        {
            var study = await _context.ImagingStudies.FirstOrDefaultAsync(s => s.Id == studyId);
            if (study == null)
                return NotFound(new { success = false, error = "Imaging study not found." });

            var assets = await _context.StudyAssets
                .Where(a => a.ImagingStudyId == study.Id)
                .ToListAsync();
            var retryable = assets.Where(a => NeedsExtraction(a.FileType) || a.FileType == "instances").ToList();
            if (retryable.Count == 0)
                return BadRequest(new { success = false, error = "This study has no extractable assets to retry." });

            foreach (var a in retryable)
            {
                // Manual retry starts FRESH: clear the durable retry/backoff +
                // lease state so the leased queue claims it immediately (not gated
                // by a stale backoff) and the attempt counter restarts.
                a.ExtractionStatus       = "Queued";
                a.ExtractionError        = null;
                a.ExtractionAttempts     = 0;
                a.ExtractionNextAttemptAt = null;
                a.ExtractionLeaseOwner   = null;
                a.ExtractionLeaseUntil   = null;
                a.ExtractionPhase        = null;
                a.ExtractionProcessedSlices = 0;
            }
            study.Status = ImagingStudyStatus.Processing;
            await _context.SaveChangesAsync(default);
            foreach (var a in retryable) _extractionQueue.Enqueue(a.Id);

            return Ok(new { success = true, data = new { imagingStudyId = study.Id, requeued = retryable.Count } });
        }

        /// <summary>Same lightweight poll, keyed by appointment.</summary>
        [HttpGet("{appointmentId}/extraction-status")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> GetExtractionStatus(string appointmentId, CancellationToken cancellationToken)
        {
            Guid.TryParse(appointmentId, out var guidId);
            var appointment = await _context.Appointments
                .AsNoTracking()
                .Where(a => (guidId != Guid.Empty && a.AppointmentId == guidId) || a.DisplayId == appointmentId)
                .Select(a => new { a.AppointmentId })
                .FirstOrDefaultAsync(cancellationToken);
            if (appointment == null)
                return NotFound(new { success = false, error = "Appointment not found." });

            var assets = await _context.StudyAssets
                .AsNoTracking()
                .Where(a => a.AppointmentId == appointment.AppointmentId)
                .Select(a => new
                {
                    assetId = a.Id, fileName = a.FileName, fileType = a.FileType,
                    extractionStatus = a.ExtractionStatus,
                    phase     = a.ExtractionPhase,
                    processed = a.ExtractionProcessedSlices,
                    total     = a.ExtractionTotalSlices,
                    percent   = a.ExtractionTotalSlices > 0
                        ? (int)Math.Round(100.0 * a.ExtractionProcessedSlices / a.ExtractionTotalSlices)
                        : 0,
                })
                .ToListAsync(cancellationToken);

            return Ok(new { success = true, data = new { status = (string?)null, assets } });
        }

        // Per-asset manifest DTOs — shared by the by-appointment and by-study
        // manifest endpoints so the viewer consumes one shape everywhere.
        /// <summary>
        /// File types the extraction worker normalises into per-slice HTJ2K
        /// blobs. Single .dcm files are included so preamble-less DICOMs
        /// (common from modality exports) come out as valid P10 the browser
        /// parser accepts — serving the raw upload broke the viewer with
        /// "DICM prefix not found".
        /// </summary>
        private static bool NeedsExtraction(string? fileType)
        {
            var t = (fileType ?? "").Trim().ToLowerInvariant();
            return t == "zip" || t == "dcm" || t == "dicom";
        }

        /// <summary>
        /// True for assets that should lazily extract on first manifest hit:
        /// legacy rows uploaded before their type was extraction-eligible.
        /// ZIPs: no status at all. Single DCMs: no status OR the old
        /// "NotApplicable" marker (they were passthrough before).
        /// </summary>
        private static bool NeedsLazyExtraction(StudyAsset a)
        {
            var t = (a.FileType ?? "").Trim().ToLowerInvariant();
            if (t == "zip") return string.IsNullOrEmpty(a.ExtractionStatus);
            if (t == "dcm" || t == "dicom")
                return string.IsNullOrEmpty(a.ExtractionStatus) || a.ExtractionStatus == "NotApplicable";
            return false;
        }

        private List<object> BuildManifestAssetDtos(List<StudyAsset> assets)
        {
            return assets.Select(a =>
            {
                // ZIPs, per-instance ("instances") uploads and single DCMs all
                // extract into the slice index. (Previously only "zip" was
                // checked, which sent instances-assets down the passthrough
                // branch — handing the viewer the staging _manifest.json URL
                // instead of the series.)
                var t = (a.FileType ?? "").Trim().ToLowerInvariant();
                var extractable = t == "zip" || t == "instances" || t == "dcm" || t == "dicom";
                if (!extractable)
                {
                    // Pass-through for non-extractable attachments (single DCM, JPG, PNG).
                    return new
                    {
                        assetId = a.Id,
                        appointmentServiceId = a.AppointmentServiceId,
                        fileName = a.FileName,
                        fileType = a.FileType,
                        blobUrl = ToCdn(a.BlobUrl),
                        extractionStatus = "NotApplicable",
                        series = (object?)null,
                    };
                }

                var isExtracted = a.ExtractionStatus == "Extracted" && a.Slices.Count > 0;
                if (!isExtracted)
                {
                    // Frontend should download + unzip this asset itself (legacy path).
                    return new
                    {
                        assetId = a.Id,
                        appointmentServiceId = a.AppointmentServiceId,
                        fileName = a.FileName,
                        fileType = a.FileType,
                        blobUrl = ToCdn(a.BlobUrl),
                        extractionStatus = a.ExtractionStatus ?? "Pending",
                        series = (object?)null,
                    };
                }

                var seriesGroups = a.Slices
                    .GroupBy(s => s.SeriesUID)
                    .Select(g =>
                    {
                        var first = g.OrderBy(s => s.InstanceNumber ?? int.MaxValue).First();
                        return new
                        {
                            seriesUID = g.Key,
                            seriesDescription = first.SeriesDescription,
                            modality = first.Modality,
                            // Thumbnail is written on one slice of the series (the
                            // first); read it from whichever slice carries it so a
                            // re-ordering or partial extraction can't blank the rail.
                            thumbnailUrl = ToCdn(g.Select(s => s.ThumbnailUrl).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? first.ThumbnailUrl),
                            slices = g.OrderBy(s => s.InstanceNumber ?? int.MaxValue)
                                      .ThenBy(s => s.SopInstanceUID)
                                      .Select(s => new
                                      {
                                          sopInstanceUID = s.SopInstanceUID,
                                          instanceNumber = s.InstanceNumber,
                                          url = ToCdn(s.BlobUrl),
                                          // Raw HTJ2K frame for byte-range progressive
                                          // loading — lifted out of the metadata JSON and
                                          // CDN-rewritten so it goes through Front Door
                                          // like every other slice URL. Null when the
                                          // slice has no streamable frame (legacy / non-
                                          // HTJ2K) → viewer uses the .dcm `url`.
                                          frameUrl = ToCdn(ExtractFrameUrl(s.MetadataJson)),
                                          // Tiny progressive-preview JPEG (blurry→sharp two-tier load),
                                          // CDN-rewritten. Null when previews weren't generated → viewer
                                          // just loads the full slice directly.
                                          previewUrl = ToCdn(ExtractPreviewUrl(s.MetadataJson)),
                                          // Strip the raw (non-CDN) frameUrl from the metadata copy — the
                                          // CDN sibling above is the one to use; a raw blob URL in the
                                          // payload is a Front-Door-bypass footgun.
                                          metadata = StripFrameUrl(s.MetadataJson),
                                      })
                                      .ToList(),
                        };
                    })
                    .ToList();

                return new
                {
                    assetId = a.Id,
                    // Multi-service rollout — every series produced
                    // from an asset inherits the asset's owning
                    // AppointmentService so the viewer can strict-
                    // match per service rather than guessing from the
                    // DICOM-tag modality (which is ambiguous when a
                    // visit has two CT services or similar).
                    appointmentServiceId = a.AppointmentServiceId,
                    fileName = a.FileName,
                    fileType = a.FileType,
                    blobUrl = ToCdn(a.BlobUrl), // kept for fallback compat
                    extractionStatus = "Extracted",
                    series = (object?)seriesGroups,
                };
            }).Cast<object>().ToList();
        }

        [HttpGet("{appointmentId}/viewer")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> GetDicomViewerConfig(string appointmentId)
        {
            try
            {
                Guid.TryParse(appointmentId, out var guidId);

                var assets = await _context.StudyAssets
                    .Where(a => (guidId != Guid.Empty && a.AppointmentId == guidId) || a.Appointment.DisplayId == appointmentId)
                    .OrderByDescending(a => a.UploadedAt)
                    .ToListAsync();

                var appointment = await _context.Appointments
                    .FirstOrDefaultAsync(a => (guidId != Guid.Empty && a.AppointmentId == guidId) || a.DisplayId == appointmentId);

                if (appointment == null)
                    return NotFound(new { success = false, error = "Appointment not found" });

                // Detect device type from User-Agent
                var userAgent = Request.Headers.UserAgent.ToString();
                var deviceInfo = GetDeviceInfo(userAgent);

                var viewerConfig = new
                {
                    appointmentId = appointment.AppointmentId,
                    patientName = appointment.PatientName,
                    modality = appointment.Modality,
                    studyDate = appointment.DateTime,
                    assets = assets.Select(a => new
                    {
                        id = a.Id,
                        fileName = a.FileName,
                        fileType = a.FileType,
                        blobUrl = ToCdn(a.BlobUrl),
                        uploadedAt = a.UploadedAt
                    }),
                    deviceInfo = deviceInfo,
                    mobileOptimizations = GetMobileOptimizations(deviceInfo)
                };

                return Ok(new { success = true, data = viewerConfig });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"Failed to get viewer configuration: {ex.Message}" });
            }
        }

        private object GetDeviceInfo(string userAgent)
        {
            var isMobile = userAgent.Contains("Mobile");
            var isTablet = userAgent.Contains("iPad") || 
                          (userAgent.Contains("Android") && !userAgent.Contains("Mobile")) ||
                          userAgent.Contains("Tablet");
            var isIOS = userAgent.Contains("iPhone") || userAgent.Contains("iPad") || userAgent.Contains("iPod");
            var isAndroid = userAgent.Contains("Android");
            var isSafari = userAgent.Contains("Safari") && !userAgent.Contains("Chrome");

            return new
            {
                isMobile = isMobile,
                isTablet = isTablet,
                isIOS = isIOS,
                isAndroid = isAndroid,
                isSafari = isSafari,
                userAgent = userAgent
            };
        }

        private object GetMobileOptimizations(object deviceInfo)
        {
            // Cast deviceInfo to access properties
            var device = deviceInfo as dynamic ?? new { isTablet = false, isIOS = false, isMobile = false };
            
            return new
            {
                // Memory settings based on device
                maxCacheSize = device.isTablet ? "512MB" : "256MB",
                preloadImages = device.isTablet ? 5 : 3,
                
                // Rendering settings
                webGLEnabled = true,
                pixelReplication = false,
                interpolation = "linear",
                
                // Touch settings
                touchGestures = new
                {
                    pan = true,
                    zoom = true,
                    windowLevel = true,
                    rotate = device.isTablet
                },
                
                // Performance settings
                maxConcurrentRequests = device.isMobile ? 2 : 4,
                networkTimeout = 30000,
                
                // iOS-specific settings
                safariOptimizations = device.isIOS ? new
                {
                    preventElasticScroll = true,
                    disableUserSelect = true,
                    touchAction = "none"
                } : null
            };
        }

        [HttpPost("upload")]
        [DisableRequestSizeLimit]
        public async Task<IActionResult> UploadStudyAsset([FromForm] StudyUploadRequest request)
        {
            try
            {
                if (request == null)
                    return BadRequest(new { success = false, error = "PROTOCOL FAILURE: Null request payload detected." });

                if (request.File == null || request.File.Length == 0)
                    return BadRequest(new { success = false, error = "PROTOCOL FAILURE: No clinical binary stream detected." });

                // RIS-only centers can attach documents but not DICOM.
                var moduleBlock = await RequireDicomCapabilityAsync(request.File.FileName);
                if (moduleBlock != null) return moduleBlock;

                // Quota applies to DICOM ingestion only (documents are tiny).
                var uploadExt = Path.GetExtension(request.File.FileName ?? string.Empty).ToLowerInvariant();
                if (DicomExtensions.Contains(uploadExt))
                {
                    var quotaBlock = await RequireStorageHeadroomAsync(_userContext.HospitalId);
                    if (quotaBlock != null) return quotaBlock;
                }

                // Per-file cap. Unlike the SAS flow the size is known up front
                // here (the file streamed through us), so fail fast before
                // pushing a giant blob to storage. [DisableRequestSizeLimit]
                // lifts Kestrel's limit; this is what actually bounds the size.
                if (request.File.Length > MaxUploadBytes)
                    return BadRequest(new { success = false, error = $"File too large. Maximum allowed is {MaxUploadBytes / (1024 * 1024)} MB.", errorCode = "FILE_TOO_LARGE" });

                using var stream = request.File.OpenReadStream();
                var fileName = request.File.FileName;
                var contentType = request.File.ContentType;
                var extension = Path.GetExtension(fileName).ToLower();

                // Tactical Upload to 'dicom-files' container for clinical isolation
                string blobUrl;
                try
                {
                    blobUrl = await _blobService.UploadFileAsync(stream, fileName, contentType, "dicom-files");
                }
                catch (Exception ex)
                {
                    var detail = ex.InnerException != null ? $"{ex.Message} → {ex.InnerException.Message}" : ex.Message;
                    return StatusCode(500, new { success = false, error = $"AZURE STORAGE FAILURE: Could not stream clinical asset to the cloud. {detail}" });
                }

                // Tactical: Verify appointment existence and retrieve HospitalId
                // Use IgnoreQueryFilters to ensure acquisition works regardless of session context
                var appointment = await _context.Appointments
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(a => a.AppointmentId == request.AppointmentId);

                if (appointment == null)
                    return NotFound(new { success = false, error = "MISSION NOT FOUND: Target appointment does not exist." });

                var tenantBlock = EnsureHospitalAccess(appointment.HospitalId);
                if (tenantBlock != null) return tenantBlock;

                // Tactical: Check for existing asset to prevent duplicates (Upsert logic)
                var existingAsset = await _context.StudyAssets
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(a => a.AppointmentId == request.AppointmentId && a.FileName == fileName);

                StudyAsset asset;
                if (existingAsset != null)
                {
                    existingAsset.BlobUrl = blobUrl;
                    existingAsset.FileType = extension.Replace(".", "");
                    existingAsset.UploadedAt = DateTime.UtcNow;
                    existingAsset.StorageBytes = request.File.Length; // re-upload replaces the blob
                    // Multi-service rollout — adopt a freshly-supplied service id
                    // even on the upsert path so re-uploading after a booking
                    // gained services correctly attaches to the right line.
                    if (request.AppointmentServiceId.HasValue)
                        existingAsset.AppointmentServiceId = request.AppointmentServiceId;
                    asset = existingAsset;
                }
                else
                {
                    asset = new StudyAsset
                    {
                        Id = Guid.NewGuid(),
                        AppointmentId = request.AppointmentId,
                        AppointmentServiceId = request.AppointmentServiceId,
                        BlobUrl = blobUrl,
                        FileName = fileName,
                        FileType = extension.Replace(".", ""),
                        UploadedAt = DateTime.UtcNow,
                        StorageBytes = request.File.Length,
                        HospitalId = appointment.HospitalId // Inherit from appointment to prevent FK conflict
                    };
                    _context.StudyAssets.Add(asset);
                }
                
                // Auto-update status to IN_PROGRESS if first asset
                if (appointment.Status != "SCANNED" && appointment.Status != "REPORTED")
                {
                    appointment.Status = "IN_PROGRESS";
                }

                // Mark for DICOM extraction (Option C). ZIPs and single DCMs
                // are normalised by the worker; other types are NotApplicable.
                if (NeedsExtraction(asset.FileType))
                {
                    asset.ExtractionStatus = "Queued";
                }

                if (IsImagingFileType(asset.FileType))
                    EnsureImagingStudy(asset, appointment, "api-upload",
                        directlyViewable: !NeedsExtraction(asset.FileType));

                await _context.SaveChangesAsync(default);
                _storage.Invalidate(appointment.HospitalId);

                if (asset.ExtractionStatus == "Queued")
                    _extractionQueue.Enqueue(asset.Id);

                return Ok(new { success = true, data = asset });
            }
            catch (Exception ex)
            {
                // Surface the inner exception too — a missing column (e.g. an
                // unapplied schema migration like ExtractionStatus / AppointmentServiceId)
                // shows up there, not in the outer DbUpdateException message.
                var detail = ex.InnerException != null ? $"{ex.Message} → {ex.InnerException.Message}" : ex.Message;
                return StatusCode(500, new { success = false, error = $"INTERNAL ACQUISITION FAILURE: {detail}" });
            }
        }

        [HttpPost("upload-token")]
        public async Task<IActionResult> RequestSasUploadToken([FromBody] SasUploadTokenRequest request)
        {
            try
            {
                if (request == null || request.AppointmentId == Guid.Empty)
                    return BadRequest(new { success = false, error = "AppointmentId is required." });

                if (string.IsNullOrWhiteSpace(request.FileName))
                    return BadRequest(new { success = false, error = "FileName is required." });

                // RIS-only centers can SAS-upload documents but not DICOM/ZIP.
                // Gating the token is sufficient for the whole SAS flow: without
                // a token nothing can be staged, so /upload-complete can't be
                // reached for a blocked file type.
                var moduleBlock = await RequireDicomCapabilityAsync(request.FileName);
                if (moduleBlock != null) return moduleBlock;

                var tokenExt = Path.GetExtension(request.FileName).ToLowerInvariant();
                if (DicomExtensions.Contains(tokenExt))
                {
                    var quotaBlock = await RequireStorageHeadroomAsync(_userContext.HospitalId);
                    if (quotaBlock != null) return quotaBlock;
                }

                // Advisory cap on the client-declared size (the authoritative
                // re-check on the verified blob runs in /upload-complete).
                if (request.FileSize > MaxUploadBytes)
                    return BadRequest(new { success = false, error = $"File too large. Maximum allowed is {MaxUploadBytes / (1024 * 1024)} MB." });

                var appointment = await _context.Appointments
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(a => a.AppointmentId == request.AppointmentId);

                if (appointment == null)
                    return NotFound(new { success = false, error = "Appointment not found." });

                var tenantBlock = EnsureHospitalAccess(appointment.HospitalId);
                if (tenantBlock != null) return tenantBlock;

                var fileName = Path.GetFileName(request.FileName);
                // Foldered path keeps blobs organised + easy to delete by appointment.
                var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                var assetId = Guid.NewGuid();
                var blobPath = $"{appointment.HospitalId:N}/{appointment.AppointmentId:N}/{stamp}_{assetId:N}_{fileName}";

                SasUploadTarget target;
                try
                {
                    target = await _blobService.GenerateSasUploadUrlAsync(
                        blobPath,
                        "dicom-files",
                        SasValidityFor(request.FileSize),
                        request.ContentType);
                }
                catch (Exception ex)
                {
                    return StatusCode(500, new { success = false, error = $"SAS_GENERATION_FAILURE: {ex.Message}" });
                }

                // NOTE: we deliberately do NOT create the StudyAsset row here. A pre-created row
                // becomes a 404-causing orphan if the PUT fails (e.g., CORS, network drop, SAS
                // expiry). The row is created in /upload-complete only after the blob is
                // confirmed to exist in Azure.
                return Ok(new
                {
                    success = true,
                    data = new
                    {
                        assetId,                              // freshly minted GUID — client sends back in /complete
                        sasUrl = target.SasUrl,
                        publicReadUrl = target.PublicReadUrl,
                        blobPath = target.BlobPath,
                        containerName = target.ContainerName,
                        expiresAt = target.ExpiresAt,
                    },
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"UPLOAD_TOKEN_FAILURE: {ex.Message}" });
            }
        }

        [HttpPost("upload-complete")]
        public async Task<IActionResult> ConfirmSasUploadComplete([FromBody] SasUploadCompleteRequest request)
        {
            try
            {
                if (request == null
                    || request.AssetId == Guid.Empty
                    || request.AppointmentId == Guid.Empty
                    || string.IsNullOrWhiteSpace(request.BlobPath)
                    || string.IsNullOrWhiteSpace(request.ContainerName)
                    || string.IsNullOrWhiteSpace(request.FileName))
                {
                    // PublicReadUrl is no longer required — it's a client-echoed
                    // value we deliberately don't trust (see below); the read URL
                    // is derived server-side from the verified container + path.
                    return BadRequest(new { success = false, error = "AssetId, AppointmentId, BlobPath, ContainerName and FileName are all required." });
                }

                var appointment = await _context.Appointments
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(a => a.AppointmentId == request.AppointmentId);
                if (appointment == null)
                    return NotFound(new { success = false, error = "Appointment not found." });

                var tenantBlock = EnsureHospitalAccess(appointment.HospitalId);
                if (tenantBlock != null) return tenantBlock;

                // Bind the blob to this appointment's tenant. The path we minted
                // in /upload-token is "{hospitalId:N}/{appointmentId:N}/...";
                // requiring that prefix stops a caller from confirming against an
                // existing blob that belongs to another center (which would then
                // be stored as this appointment's asset and served to its users).
                var expectedPrefix = $"{appointment.HospitalId:N}/{appointment.AppointmentId:N}/";
                if (!request.BlobPath.Replace('\\', '/').TrimStart('/')
                        .StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest(new { success = false, error = "BlobPath does not belong to this appointment." });
                }

                // Verify existence AND meter size in ONE round-trip before writing
                // any DB row — a separate exists-then-size probe doubled the
                // remote-storage latency of this "binding" step.
                var (exists, actualBytes) = await _blobService.TryGetBlobInfoAsync(request.BlobPath, request.ContainerName);
                if (!exists)
                {
                    return BadRequest(new
                    {
                        success = false,
                        error = "Blob not found in Azure. The PUT may have failed (most commonly: CORS not yet configured on the storage account) or the SAS expired before upload finished.",
                    });
                }

                return await FinalizeAppointmentUploadAsync(
                    appointment, request.AssetId, request.AppointmentServiceId,
                    request.BlobPath, request.ContainerName, request.FileName, actualBytes, "sas-upload");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"UPLOAD_COMPLETE_FAILURE: {ex.Message}" });
            }
        }

        // ── Multipart (parallel) direct upload ──────────────────────────────
        // Path-based, backend-agnostic companions to /upload-token. The client
        // first calls /upload-token (which mints the assetId + blobPath and, via
        // the returned sasUrl host, reveals Azure vs S3). For a LARGE file on the
        // S3/MinIO backend it swaps the single PUT for: initiate → PUT N parts in
        // parallel → complete → then the SAME /upload-complete it always calls
        // (which verifies the assembled blob + enforces size/quota + writes the
        // row). A single TCP stream is throughput-capped by its bandwidth-delay
        // product on a high-RTT link; fanning parts out across connections
        // saturates the pipe — typically a multi-x speedup for big DICOM ZIPs.
        //
        // No module/quota gate here: the preceding /upload-token already ran the
        // DICOM-capability + storage-headroom checks, and /upload-complete is the
        // authoritative size/quota gate. These endpoints only move bytes.

        [HttpPost("upload-multipart/initiate")]
        public async Task<IActionResult> InitiateMultipartUpload([FromBody] MultipartInitiateRequest request)
        {
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.BlobPath) || string.IsNullOrWhiteSpace(request.ContainerName))
                    return BadRequest(new { success = false, error = "BlobPath and ContainerName are required." });
                if (request.PartCount < 1 || request.PartCount > MaxMultipartParts)
                    return BadRequest(new { success = false, error = $"PartCount must be between 1 and {MaxMultipartParts}." });

                var tenantBlock = EnsureBlobPathTenant(request.BlobPath);
                if (tenantBlock != null) return tenantBlock;

                // Advisory cap on the client-declared size (the authoritative
                // re-check runs in /upload-complete on the assembled blob).
                if (request.FileSize.HasValue && request.FileSize.Value > MaxUploadBytes)
                    return BadRequest(new { success = false, error = $"File too large. Maximum allowed is {MaxUploadBytes / (1024 * 1024)} MB." });

                MultipartUploadInit init;
                try
                {
                    init = await _blobService.InitiateMultipartUploadAsync(
                        request.BlobPath, request.ContainerName, request.PartCount,
                        SasValidityFor(request.FileSize ?? 0), request.ContentType);
                }
                catch (NotSupportedException)
                {
                    // Azure backend — signal the client to use its block path.
                    return StatusCode(StatusCodes.Status409Conflict, new { success = false, errorCode = "MULTIPART_NOT_SUPPORTED", error = "Multipart upload is not supported on this storage backend; use the block-upload path." });
                }
                catch (Exception ex)
                {
                    return StatusCode(500, new { success = false, error = $"MULTIPART_INITIATE_FAILURE: {ex.Message}" });
                }

                return Ok(new
                {
                    success = true,
                    data = new
                    {
                        uploadId = init.UploadId,
                        blobPath = init.BlobPath,
                        containerName = init.ContainerName,
                        publicReadUrl = init.PublicReadUrl,
                        parts = init.Parts.Select(p => new { partNumber = p.PartNumber, url = p.Url }),
                        expiresAt = init.ExpiresAt,
                    },
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"MULTIPART_INITIATE_FAILURE: {ex.Message}" });
            }
        }

        [HttpPost("upload-multipart/complete")]
        public async Task<IActionResult> CompleteMultipartUpload([FromBody] MultipartCompleteRequest request)
        {
            try
            {
                if (request == null
                    || string.IsNullOrWhiteSpace(request.BlobPath)
                    || string.IsNullOrWhiteSpace(request.ContainerName)
                    || string.IsNullOrWhiteSpace(request.UploadId)
                    || request.Parts == null || request.Parts.Count == 0)
                {
                    return BadRequest(new { success = false, error = "BlobPath, ContainerName, UploadId and a non-empty Parts list are all required." });
                }

                var tenantBlock = EnsureBlobPathTenant(request.BlobPath);
                if (tenantBlock != null) return tenantBlock;

                try
                {
                    await _blobService.CompleteMultipartUploadAsync(
                        request.BlobPath, request.ContainerName, request.UploadId,
                        request.Parts.Select(p => new MultipartCompletedPart { PartNumber = p.PartNumber, ETag = p.ETag }));
                }
                catch (Exception ex)
                {
                    // Parts didn't assemble (missing part, wrong ETag, expired
                    // upload id). Abort to release staged parts, then surface it.
                    try { await _blobService.AbortMultipartUploadAsync(request.BlobPath, request.ContainerName, request.UploadId); } catch { /* best-effort */ }
                    return StatusCode(500, new { success = false, error = $"MULTIPART_COMPLETE_FAILURE: {ex.Message}" });
                }

                // MERGED FINALIZE: if the client passed binding context, create the
                // StudyAsset row right here — the object is now assembled, so
                // existence is guaranteed — instead of a second /upload-complete
                // round-trip. Size is metered with one HEAD (still authoritative,
                // never the client-declared size). Without context, fall back to
                // the legacy two-call flow.
                if (request.AssetId is Guid assetId && assetId != Guid.Empty
                    && !string.IsNullOrWhiteSpace(request.FileName)
                    && (request.AppointmentId.HasValue || request.ImagingStudyId.HasValue))
                {
                    var (_, actualBytes) = await _blobService.TryGetBlobInfoAsync(request.BlobPath, request.ContainerName);

                    if (request.AppointmentId is Guid apptId && apptId != Guid.Empty)
                    {
                        var appointment = await _context.Appointments
                            .IgnoreQueryFilters()
                            .FirstOrDefaultAsync(a => a.AppointmentId == apptId);
                        if (appointment == null)
                            return NotFound(new { success = false, error = "Appointment not found." });
                        var apptTenant = EnsureHospitalAccess(appointment.HospitalId);
                        if (apptTenant != null) return apptTenant;
                        var apptPrefix = $"{appointment.HospitalId:N}/{appointment.AppointmentId:N}/";
                        if (!request.BlobPath.Replace('\\', '/').TrimStart('/').StartsWith(apptPrefix, StringComparison.OrdinalIgnoreCase))
                            return BadRequest(new { success = false, error = "BlobPath does not belong to this appointment." });
                        return await FinalizeAppointmentUploadAsync(
                            appointment, assetId, request.AppointmentServiceId,
                            request.BlobPath, request.ContainerName, request.FileName, actualBytes, "sas-upload");
                    }

                    var (study, studyErr) = await LoadStudyForWriteAsync(request.ImagingStudyId!.Value);
                    if (studyErr != null) return studyErr;
                    var studyPrefix = $"{study!.HospitalId:N}/{study.Id:N}/";
                    if (!request.BlobPath.Replace('\\', '/').TrimStart('/').StartsWith(studyPrefix, StringComparison.OrdinalIgnoreCase))
                        return BadRequest(new { success = false, error = "BlobPath does not belong to this study." });
                    return await FinalizeStudyUploadAsync(
                        study, assetId, request.BlobPath, request.ContainerName, request.FileName, actualBytes);
                }

                // Legacy: no binding context → the client calls /upload-complete
                // (or /studies/{id}/upload-complete) next against this blobPath.
                return Ok(new { success = true, data = new { blobPath = request.BlobPath, containerName = request.ContainerName } });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"MULTIPART_COMPLETE_FAILURE: {ex.Message}" });
            }
        }

        [HttpPost("upload-multipart/abort")]
        public async Task<IActionResult> AbortMultipartUpload([FromBody] MultipartAbortRequest request)
        {
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.BlobPath) || string.IsNullOrWhiteSpace(request.ContainerName) || string.IsNullOrWhiteSpace(request.UploadId))
                    return BadRequest(new { success = false, error = "BlobPath, ContainerName and UploadId are required." });

                var tenantBlock = EnsureBlobPathTenant(request.BlobPath);
                if (tenantBlock != null) return tenantBlock;

                try { await _blobService.AbortMultipartUploadAsync(request.BlobPath, request.ContainerName, request.UploadId); }
                catch { /* best-effort cleanup */ }
                return Ok(new { success = true });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"MULTIPART_ABORT_FAILURE: {ex.Message}" });
            }
        }

        // ── Per-instance ingest (SAS-per-file) ──────────────────────────────
        // The bridge uploads each DICOM instance straight to a staging blob via
        // SAS (no whole-study ZIP), then calls /register. Removes the server
        // unzip step; the existing extraction worker transcodes the staged
        // instances to HTJ2K and builds the slice index exactly as for a ZIP.

        [HttpPost("instance-upload/request-sas")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> RequestInstanceUploadSas([FromBody] InstanceUploadSasRequest request)
        {
            try
            {
                if (request == null || request.AppointmentId == Guid.Empty)
                    return BadRequest(new { success = false, error = "AppointmentId is required." });
                if (request.Count <= 0 || request.Count > 5000)
                    return BadRequest(new { success = false, error = "Count must be between 1 and 5000." });

                var appointment = await _context.Appointments
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(a => a.AppointmentId == request.AppointmentId);
                if (appointment == null)
                    return NotFound(new { success = false, error = "Appointment not found." });

                var tenantBlock = EnsureHospitalAccess(appointment.HospitalId);
                if (tenantBlock != null) return tenantBlock;

                var quotaBlock = await RequireStorageHeadroomAsync(appointment.HospitalId);
                if (quotaBlock != null) return quotaBlock;

                // Mint the asset id now so staging blobs live under it; /register
                // and the worker find + reference them deterministically.
                var assetId = Guid.NewGuid();
                var targets = new List<object>(request.Count);
                for (int i = 0; i < request.Count; i++)
                {
                    var blobPath = $"{appointment.HospitalId:N}/{appointment.AppointmentId:N}/staging/{assetId:N}/{i:D5}.dcm";
                    var t = await _blobService.GenerateSasUploadUrlAsync(
                        blobPath, "dicom-files", TimeSpan.FromHours(2), "application/dicom");
                    targets.Add(new { index = i, sasUrl = t.SasUrl, publicReadUrl = t.PublicReadUrl, blobPath = t.BlobPath });
                }

                return Ok(new { success = true, data = new { assetId, containerName = "dicom-files", targets } });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"INSTANCE_SAS_FAILURE: {ex.Message}" });
            }
        }

        [HttpPost("instance-upload/register")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> RegisterInstanceUpload([FromBody] InstanceUploadRegisterRequest request)
        {
            try
            {
                if (request == null || request.AssetId == Guid.Empty || request.AppointmentId == Guid.Empty)
                    return BadRequest(new { success = false, error = "AssetId and AppointmentId are required." });
                if (request.InstanceUrls == null || request.InstanceUrls.Count == 0)
                    return BadRequest(new { success = false, error = "At least one staged instance URL is required." });

                var appointment = await _context.Appointments
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(a => a.AppointmentId == request.AppointmentId);
                if (appointment == null)
                    return NotFound(new { success = false, error = "Appointment not found." });

                var tenantBlock = EnsureHospitalAccess(appointment.HospitalId);
                if (tenantBlock != null) return tenantBlock;

                // Bind every staged instance to this appointment + asset. The SAS
                // paths we minted in /instance-upload/request-sas all live under
                // "{hospitalId:N}/{appointmentId:N}/staging/{assetId:N}/". Without
                // this check a caller could register blob URLs pointing at another
                // center's data and have the worker fold them into this study.
                var stagingPrefix = $"{appointment.HospitalId:N}/{appointment.AppointmentId:N}/staging/{request.AssetId:N}/";
                foreach (var url in request.InstanceUrls)
                {
                    var p = BlobPathFromUrl(url, "dicom-files");
                    if (p == null || !p.Replace('\\', '/').TrimStart('/')
                            .StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return BadRequest(new { success = false, error = "One or more instance URLs do not belong to this appointment's staging area." });
                    }
                }

                // Parity with /upload-complete — verify the staged blobs actually
                // landed before creating an asset that references them. Sample
                // the first + last (full N HEAD requests would be slow for a
                // 200-slice study); a sample catches the gross failure modes:
                // wrong container, CORS, or every PUT having silently failed.
                var sampleUrls = new List<string> { request.InstanceUrls[0] };
                if (request.InstanceUrls.Count > 1)
                    sampleUrls.Add(request.InstanceUrls[request.InstanceUrls.Count - 1]);
                foreach (var url in sampleUrls)
                {
                    var path = BlobPathFromUrl(url, "dicom-files");
                    if (path == null || !await _blobService.BlobExistsAsync(path, "dicom-files"))
                    {
                        return BadRequest(new
                        {
                            success = false,
                            error = "Staged instance blob not found in Azure — the PUT likely failed (CORS not configured on the storage account, or the SAS expired) before register. Re-upload the instances and retry.",
                        });
                    }
                }

                // Write a tiny manifest listing the staged instance blobs. The
                // extraction worker reads it (asset.BlobUrl points here), then
                // transcodes each to HTJ2K + builds the slice index. The JSON
                // property name ("Instances") matches the worker's reader.
                var manifestJson = System.Text.Json.JsonSerializer.Serialize(new { Instances = request.InstanceUrls });
                var manifestPath = $"{appointment.HospitalId:N}/{appointment.AppointmentId:N}/staging/{request.AssetId:N}/_manifest.json";
                string manifestUrl;
                using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(manifestJson)))
                {
                    manifestUrl = await _blobService.UploadFileAtPathAsync(ms, manifestPath, "application/json", "dicom-files");
                }

                var asset = await _context.StudyAssets
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(a => a.Id == request.AssetId);
                if (asset == null)
                {
                    asset = new StudyAsset
                    {
                        Id = request.AssetId,
                        AppointmentId = request.AppointmentId,
                        AppointmentServiceId = request.AppointmentServiceId,
                        BlobUrl = manifestUrl,
                        FileName = $"study_{request.InstanceUrls.Count}_instances",
                        FileType = "instances",
                        UploadedAt = DateTime.UtcNow,
                        HospitalId = appointment.HospitalId,
                        ExtractionStatus = "Queued",
                    };
                    _context.StudyAssets.Add(asset);
                }
                else
                {
                    asset.BlobUrl = manifestUrl;
                    asset.FileType = "instances";
                    asset.UploadedAt = DateTime.UtcNow;
                    asset.ExtractionStatus = "Queued";
                    if (request.AppointmentServiceId.HasValue)
                        asset.AppointmentServiceId = request.AppointmentServiceId;
                }

                EnsureImagingStudy(asset, appointment, "bridge", directlyViewable: false);

                if (appointment.Status != "SCANNED" && appointment.Status != "REPORTED")
                    appointment.Status = "IN_PROGRESS";

                await _context.SaveChangesAsync(default);
                _extractionQueue.Enqueue(asset.Id);

                return Ok(new { success = true, data = asset });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"INSTANCE_REGISTER_FAILURE: {ex.Message}" });
            }
        }

        // ── Cloud PACS-only: appointment-free study ingestion ───────────────
        // These mirror the appointment-based endpoints above, but a study —
        // not an appointment — is the owner. Assets are stamped with
        // ImagingStudyId and AppointmentId = null; blobs are foldered by
        // {hospital}/{study}/... which the extraction worker already handles
        // (it scopes by AppointmentId ?? ImagingStudyId ?? assetId). All are
        // PACS-only surfaces, so they carry [RequiresModule(PACS)].

        // Loads a study for a write and tenant-guards it. IgnoreQueryFilters so
        // a group user's active center can differ from the study's center (the
        // guard, not the filter, enforces access — same pattern as uploads).
        private async Task<(ImagingStudy? study, IActionResult? error)> LoadStudyForWriteAsync(Guid studyId)
        {
            var study = await _context.ImagingStudies
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(s => s.Id == studyId);
            if (study == null)
                return (null, NotFound(new { success = false, error = "Imaging study not found." }));
            var block = EnsureHospitalAccess(study.HospitalId);
            if (block != null) return (null, block);
            return (study, null);
        }

        [HttpPost("studies/register")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> RegisterStudy([FromBody] StudyRegisterRequest request)
        {
            try
            {
                if (request == null) return BadRequest(new { success = false, error = "Request body is required." });
                var hospitalId = _userContext.HospitalId;

                // Upsert by (HospitalId, StudyInstanceUID) when the UID is known
                // (the web Upload Center supplies it). Otherwise always a new row.
                ImagingStudy? study = null;
                var uid = string.IsNullOrWhiteSpace(request.StudyInstanceUID) ? null : request.StudyInstanceUID.Trim();
                if (uid != null)
                {
                    study = await _context.ImagingStudies
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(s => s.HospitalId == hospitalId && s.StudyInstanceUID == uid);
                }

                if (study == null)
                {
                    study = new ImagingStudy
                    {
                        Id = Guid.NewGuid(),
                        HospitalId = hospitalId,
                        StudyInstanceUID = uid,
                        PatientName = request.PatientName,
                        DicomPatientId = request.DicomPatientId,
                        AccessionNumber = request.AccessionNumber,
                        Modality = request.Modality,
                        StudyDate = request.StudyDate,
                        StudyDescription = request.StudyDescription,
                        Source = string.IsNullOrWhiteSpace(request.Source) ? "web-upload" : request.Source,
                        Status = ImagingStudyStatus.Received,
                        MatchStatus = ImagingStudyMatchStatus.Unmatched,
                        CreatedAt = DateTime.UtcNow,
                    };
                    _context.ImagingStudies.Add(study);
                    await _context.SaveChangesAsync(default);
                    // Server-side matching is applied here (and again after
                    // extraction refines the real DICOM tags) — see
                    // IStudyMatchingService wiring.
                    await _matching.TryMatchAsync(study, default);
                    await _context.SaveChangesAsync(default);
                }
                else
                {
                    // Fill any demographics the caller now supplies (don't clobber).
                    study.PatientName ??= request.PatientName;
                    study.DicomPatientId ??= request.DicomPatientId;
                    study.AccessionNumber ??= request.AccessionNumber;
                    study.Modality ??= request.Modality;
                    study.StudyDate ??= request.StudyDate;
                    study.StudyDescription ??= request.StudyDescription;
                    await _context.SaveChangesAsync(default);
                }

                return Ok(new
                {
                    success = true,
                    data = new { imagingStudyId = study.Id, status = study.Status, matchStatus = study.MatchStatus },
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_REGISTER_FAILURE: {ex.Message}" });
            }
        }

        [HttpPost("studies/{studyId:guid}/upload-token")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> RequestStudyUploadToken(Guid studyId, [FromBody] StudyUploadTokenRequest request)
        {
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.FileName))
                    return BadRequest(new { success = false, error = "FileName is required." });

                var (study, error) = await LoadStudyForWriteAsync(studyId);
                if (error != null) return error;

                var quotaBlock = await RequireStorageHeadroomAsync(study!.HospitalId);
                if (quotaBlock != null) return quotaBlock;

                // Advisory cap on the client-declared size (the authoritative
                // re-check on the verified blob runs in /upload-complete).
                if (request.FileSize > MaxUploadBytes)
                    return BadRequest(new { success = false, error = $"File too large. Maximum allowed is {MaxUploadBytes / (1024 * 1024)} MB." });

                var fileName = Path.GetFileName(request.FileName);
                var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                var assetId = Guid.NewGuid();
                var blobPath = $"{study.HospitalId:N}/{study.Id:N}/{stamp}_{assetId:N}_{fileName}";

                SasUploadTarget target;
                try
                {
                    target = await _blobService.GenerateSasUploadUrlAsync(
                        blobPath, "dicom-files", SasValidityFor(request.FileSize), request.ContentType);
                }
                catch (Exception ex)
                {
                    return StatusCode(500, new { success = false, error = $"SAS_GENERATION_FAILURE: {ex.Message}" });
                }

                return Ok(new
                {
                    success = true,
                    data = new
                    {
                        assetId,
                        sasUrl = target.SasUrl,
                        publicReadUrl = target.PublicReadUrl,
                        blobPath = target.BlobPath,
                        containerName = target.ContainerName,
                        expiresAt = target.ExpiresAt,
                    },
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_UPLOAD_TOKEN_FAILURE: {ex.Message}" });
            }
        }

        [HttpPost("studies/{studyId:guid}/upload-complete")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> CompleteStudyUpload(Guid studyId, [FromBody] StudyUploadCompleteRequest request)
        {
            try
            {
                if (request == null
                    || request.AssetId == Guid.Empty
                    || string.IsNullOrWhiteSpace(request.BlobPath)
                    || string.IsNullOrWhiteSpace(request.ContainerName)
                    || string.IsNullOrWhiteSpace(request.FileName))
                {
                    return BadRequest(new { success = false, error = "AssetId, BlobPath, ContainerName and FileName are all required." });
                }

                var (study, error) = await LoadStudyForWriteAsync(studyId);
                if (error != null) return error;

                // Bind the blob to this study's tenant + id (see upload-complete).
                var expectedPrefix = $"{study!.HospitalId:N}/{study.Id:N}/";
                if (!request.BlobPath.Replace('\\', '/').TrimStart('/')
                        .StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest(new { success = false, error = "BlobPath does not belong to this study." });
                }

                // One round-trip for existence + size (see /upload-complete).
                var (exists, actualBytes) = await _blobService.TryGetBlobInfoAsync(request.BlobPath, request.ContainerName);
                if (!exists)
                {
                    return BadRequest(new { success = false, error = "Blob not found in Azure. The PUT may have failed or the SAS expired before upload finished." });
                }

                return await FinalizeStudyUploadAsync(
                    study, request.AssetId, request.BlobPath, request.ContainerName, request.FileName, actualBytes);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_UPLOAD_COMPLETE_FAILURE: {ex.Message}" });
            }
        }

        [HttpPost("studies/{studyId:guid}/instance-upload/request-sas")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> RequestStudyInstanceSas(Guid studyId, [FromBody] StudyInstanceSasRequest request)
        {
            try
            {
                if (request == null || request.Count <= 0 || request.Count > 5000)
                    return BadRequest(new { success = false, error = "Count must be between 1 and 5000." });

                var (study, error) = await LoadStudyForWriteAsync(studyId);
                if (error != null) return error;

                var quotaBlock = await RequireStorageHeadroomAsync(study!.HospitalId);
                if (quotaBlock != null) return quotaBlock;

                var assetId = Guid.NewGuid();
                var targets = new List<object>(request.Count);
                for (int i = 0; i < request.Count; i++)
                {
                    var blobPath = $"{study.HospitalId:N}/{study.Id:N}/staging/{assetId:N}/{i:D5}.dcm";
                    var t = await _blobService.GenerateSasUploadUrlAsync(
                        blobPath, "dicom-files", TimeSpan.FromHours(2), "application/dicom");
                    targets.Add(new { index = i, sasUrl = t.SasUrl, publicReadUrl = t.PublicReadUrl, blobPath = t.BlobPath });
                }

                return Ok(new { success = true, data = new { assetId, containerName = "dicom-files", targets } });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_INSTANCE_SAS_FAILURE: {ex.Message}" });
            }
        }

        [HttpPost("studies/{studyId:guid}/instance-upload/register")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> RegisterStudyInstanceUpload(Guid studyId, [FromBody] StudyInstanceRegisterRequest request)
        {
            try
            {
                if (request == null || request.AssetId == Guid.Empty)
                    return BadRequest(new { success = false, error = "AssetId is required." });
                if (request.InstanceUrls == null || request.InstanceUrls.Count == 0)
                    return BadRequest(new { success = false, error = "At least one staged instance URL is required." });

                var (study, error) = await LoadStudyForWriteAsync(studyId);
                if (error != null) return error;

                var stagingPrefix = $"{study!.HospitalId:N}/{study.Id:N}/staging/{request.AssetId:N}/";
                foreach (var url in request.InstanceUrls)
                {
                    var p = BlobPathFromUrl(url, "dicom-files");
                    if (p == null || !p.Replace('\\', '/').TrimStart('/')
                            .StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return BadRequest(new { success = false, error = "One or more instance URLs do not belong to this study's staging area." });
                    }
                }

                var sampleUrls = new List<string> { request.InstanceUrls[0] };
                if (request.InstanceUrls.Count > 1)
                    sampleUrls.Add(request.InstanceUrls[request.InstanceUrls.Count - 1]);
                foreach (var url in sampleUrls)
                {
                    var path = BlobPathFromUrl(url, "dicom-files");
                    if (path == null || !await _blobService.BlobExistsAsync(path, "dicom-files"))
                        return BadRequest(new { success = false, error = "Staged instance blob not found in Azure — re-upload the instances and retry." });
                }

                var manifestJson = System.Text.Json.JsonSerializer.Serialize(new { Instances = request.InstanceUrls });
                var manifestPath = $"{study.HospitalId:N}/{study.Id:N}/staging/{request.AssetId:N}/_manifest.json";
                string manifestUrl;
                using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(manifestJson)))
                {
                    manifestUrl = await _blobService.UploadFileAtPathAsync(ms, manifestPath, "application/json", "dicom-files");
                }

                var asset = await _context.StudyAssets
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(a => a.Id == request.AssetId);
                if (asset == null)
                {
                    asset = new StudyAsset
                    {
                        Id = request.AssetId,
                        ImagingStudyId = study.Id,
                        AppointmentId = null,
                        BlobUrl = manifestUrl,
                        FileName = $"study_{request.InstanceUrls.Count}_instances",
                        FileType = "instances",
                        UploadedAt = DateTime.UtcNow,
                        HospitalId = study.HospitalId,
                        ExtractionStatus = "Queued",
                    };
                    _context.StudyAssets.Add(asset);
                }
                else
                {
                    asset.BlobUrl = manifestUrl;
                    asset.FileType = "instances";
                    asset.UploadedAt = DateTime.UtcNow;
                    asset.ExtractionStatus = "Queued";
                    asset.ImagingStudyId = study.Id;
                }

                await _context.SaveChangesAsync(default);
                _extractionQueue.Enqueue(asset.Id);

                return Ok(new { success = true, data = asset });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_INSTANCE_REGISTER_FAILURE: {ex.Message}" });
            }
        }

        // ── Study browser / inbox / assign (PACS-only worklist) ─────────────

        [HttpGet("studies")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> ListStudies(
            [FromQuery] string? status = null,
            [FromQuery] bool? assigned = null,
            [FromQuery] string? modality = null,
            [FromQuery] string? q = null,
            [FromQuery] DateTime? from = null,
            [FromQuery] DateTime? to = null,
            [FromQuery] string? sortBy = null,
            [FromQuery] string? sortDir = null,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 50)
        {
            try
            {
                if (page < 1) page = 1;
                pageSize = Math.Clamp(pageSize, 1, 200);

                // Tenant-scoped by the global query filter (HospitalId == active center).
                var query = _context.ImagingStudies.AsNoTracking();

                if (!string.IsNullOrWhiteSpace(status))
                    query = query.Where(s => s.Status == status);
                if (!string.IsNullOrWhiteSpace(modality))
                    query = query.Where(s => s.Modality == modality);
                // Date filter on the study date, falling back to upload time for
                // legacy rows without a DICOM study date. `to` is inclusive
                // (covers the whole day).
                if (from.HasValue)
                {
                    var f = from.Value.Date;
                    query = query.Where(s => (s.StudyDate ?? s.CreatedAt) >= f);
                }
                if (to.HasValue)
                {
                    var t = to.Value.Date.AddDays(1);
                    query = query.Where(s => (s.StudyDate ?? s.CreatedAt) < t);
                }
                // The inbox is studies linked to neither a patient nor an
                // appointment — robust regardless of MatchStatus, so RIS+PACS
                // appointment-linked studies are never wrongly inboxed.
                if (assigned == false)
                    query = query.Where(s => s.AppointmentId == null && s.PatientId == null);
                else if (assigned == true)
                    query = query.Where(s => s.AppointmentId != null || s.PatientId != null);
                if (!string.IsNullOrWhiteSpace(q))
                {
                    var term = q.Trim();
                    query = query.Where(s =>
                        (s.PatientName != null && s.PatientName.Contains(term)) ||
                        (s.DicomPatientId != null && s.DicomPatientId.Contains(term)) ||
                        (s.AccessionNumber != null && s.AccessionNumber.Contains(term)));
                }

                var total = await query.CountAsync();

                // Column sorting. `size` orders by the per-study StorageBytes sum
                // (a correlated sum — runs only when the user explicitly sorts by
                // it). Everything else is a plain column. Default: newest first.
                var asc = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase);
                var ordered = (sortBy?.ToLowerInvariant()) switch
                {
                    "patient" or "patientname" => asc ? query.OrderBy(s => s.PatientName) : query.OrderByDescending(s => s.PatientName),
                    "modality" => asc ? query.OrderBy(s => s.Modality) : query.OrderByDescending(s => s.Modality),
                    "studydate" or "date" => asc ? query.OrderBy(s => s.StudyDate) : query.OrderByDescending(s => s.StudyDate),
                    "accession" or "accessionnumber" => asc ? query.OrderBy(s => s.AccessionNumber) : query.OrderByDescending(s => s.AccessionNumber),
                    "status" => asc ? query.OrderBy(s => s.Status) : query.OrderByDescending(s => s.Status),
                    "size" or "sizebytes" => asc
                        ? query.OrderBy(s => _context.StudyAssets.Where(a => a.ImagingStudyId == s.Id).Sum(a => (long?)a.StorageBytes) ?? 0)
                        : query.OrderByDescending(s => _context.StudyAssets.Where(a => a.ImagingStudyId == s.Id).Sum(a => (long?)a.StorageBytes) ?? 0),
                    _ => asc ? query.OrderBy(s => s.CreatedAt) : query.OrderByDescending(s => s.CreatedAt),
                };

                // Fetch the page first, then get all asset counts in ONE grouped
                // query (was a correlated subquery per row — N counts per page).
                var pageRows = await ordered
                    .Skip((page - 1) * pageSize)
                    .Take(pageSize)
                    .Select(s => new
                    {
                        s.Id,
                        s.StudyInstanceUID,
                        s.PatientName,
                        s.DicomPatientId,
                        s.AccessionNumber,
                        s.Modality,
                        s.StudyDate,
                        s.StudyDescription,
                        s.Status,
                        s.MatchStatus,
                        s.AppointmentId,
                        s.PatientId,
                        s.CreatedAt,
                    })
                    .ToListAsync();

                // One asset query for the page → count, total size, and the
                // failure reason (so the worklist can show WHY a study failed
                // and how much storage it uses), aggregated in memory.
                var pageIds = pageRows.Select(r => r.Id).ToList();
                var pageAssets = await _context.StudyAssets
                    .Where(a => a.ImagingStudyId != null && pageIds.Contains(a.ImagingStudyId.Value))
                    .Select(a => new { StudyId = a.ImagingStudyId!.Value, a.StorageBytes, a.ExtractionStatus, a.ExtractionError,
                                       a.ExtractionPhase, a.ExtractionProcessedSlices, a.ExtractionTotalSlices })
                    .ToListAsync();
                var byStudy = pageAssets
                    .GroupBy(a => a.StudyId)
                    .ToDictionary(g => g.Key, g => new
                    {
                        Count = g.Count(),
                        Size = g.Sum(x => x.StorageBytes),
                        Error = g.Where(x => x.ExtractionStatus == "Failed" && !string.IsNullOrWhiteSpace(x.ExtractionError))
                                 .Select(x => x.ExtractionError).FirstOrDefault(),
                        // Live extraction progress (summed across the study's assets)
                        // so the worklist can show a loader + % per processing study.
                        Phase     = g.Select(x => x.ExtractionPhase).FirstOrDefault(p => !string.IsNullOrEmpty(p)),
                        Processed = g.Sum(x => x.ExtractionProcessedSlices),
                        Total     = g.Sum(x => x.ExtractionTotalSlices),
                    });

                // Report status per study (None / Draft / Finalized). A report
                // links to a study by ImagingStudyId (PACS-only) OR AppointmentId
                // (appointment-linked), so match either. The global hospital query
                // filter scopes these to the current centre automatically.
                var pageApptIds = pageRows.Where(r => r.AppointmentId != null)
                                          .Select(r => r.AppointmentId!.Value).Distinct().ToList();
                var reportRows = await _context.DiagnosticReports
                    .Where(r => (r.ImagingStudyId != null && pageIds.Contains(r.ImagingStudyId.Value))
                             || (r.AppointmentId != null && pageApptIds.Contains(r.AppointmentId.Value)))
                    .Select(r => new { r.ImagingStudyId, r.AppointmentId, r.IsFinalized, r.Status })
                    .ToListAsync();

                var items = pageRows.Select(s =>
                {
                    byStudy.TryGetValue(s.Id, out var agg);
                    // Sign-off precedence: Final/Addended > Preliminary > Draft.
                    // (IsFinalized is the back-compat shim — true only for
                    // Final/Addended — so old rows without a Status still resolve.)
                    var studyReports = reportRows.Where(r =>
                        r.ImagingStudyId == s.Id ||
                        (s.AppointmentId != null && r.AppointmentId == s.AppointmentId.Value)).ToList();
                    var reportStatus =
                        studyReports.Count == 0 ? "None"
                        : studyReports.Any(r => r.IsFinalized
                                                || r.Status == "Final" || r.Status == "Addended") ? "Finalized"
                        : studyReports.Any(r => r.Status == "Preliminary") ? "Preliminary"
                        : "Draft";
                    return new
                    {
                        imagingStudyId = s.Id,
                        s.StudyInstanceUID,
                        s.PatientName,
                        s.DicomPatientId,
                        s.AccessionNumber,
                        s.Modality,
                        s.StudyDate,
                        s.StudyDescription,
                        s.Status,
                        s.MatchStatus,
                        s.AppointmentId,
                        s.PatientId,
                        s.CreatedAt,
                        assetCount = agg?.Count ?? 0,
                        sizeBytes = agg?.Size ?? 0L,
                        reportStatus, // "None" | "Draft" | "Finalized" — drives the worklist report badge
                        extractionError = string.Equals(s.Status, "Failed", StringComparison.OrdinalIgnoreCase) ? agg?.Error : null,
                        // Live progress for the loader + % shown on processing rows.
                        progressPhase = agg?.Phase,
                        progressProcessed = agg?.Processed ?? 0,
                        progressTotal = agg?.Total ?? 0,
                        progressPercent = (agg?.Total ?? 0) > 0
                            ? (int)Math.Round(100.0 * (agg?.Processed ?? 0) / agg!.Total)
                            : 0,
                    };
                }).ToList();

                // Whole-centre storage usage so the worklist can show a meter.
                long usedBytes = 0; long? quotaBytes = null;
                try
                {
                    var usage = await _storage.GetUsageAsync(_userContext.HospitalId);
                    usedBytes = usage.UsedBytes;
                    quotaBytes = usage.IncludedBytes;
                }
                catch { /* metering is best-effort for the list header */ }

                return Ok(new { success = true, data = new { total, page, pageSize, items, usedBytes, quotaBytes } });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_LIST_FAILURE: {ex.Message}" });
            }
        }

        [HttpGet("studies/{studyId:guid}")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> GetStudyDetail(Guid studyId)
        {
            try
            {
                // Tenant-scoped by the global query filter.
                var study = await _context.ImagingStudies
                    .FirstOrDefaultAsync(s => s.Id == studyId);
                if (study == null)
                    return NotFound(new { success = false, error = "Imaging study not found." });

                var assets = await _context.StudyAssets
                    .Where(a => a.ImagingStudyId == study.Id)
                    .Include(a => a.Slices)
                    .OrderByDescending(a => a.UploadedAt)
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    data = new
                    {
                        imagingStudyId = study.Id,
                        study.StudyInstanceUID,
                        study.PatientName,
                        study.DicomPatientId,
                        study.AccessionNumber,
                        study.Modality,
                        study.StudyDate,
                        study.StudyDescription,
                        study.Status,
                        study.MatchStatus,
                        study.AppointmentId,
                        study.PatientId,
                        study.CreatedAt,
                        assets = BuildManifestAssetDtos(assets),
                    },
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_DETAIL_FAILURE: {ex.Message}" });
            }
        }

        [HttpPost("studies/{studyId:guid}/assign")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> AssignStudy(Guid studyId, [FromBody] StudyAssignRequest request)
        {
            try
            {
                if (request == null || (request.PatientId == null && request.AppointmentId == null))
                    return BadRequest(new { success = false, error = "Provide a PatientId and/or an AppointmentId." });

                var (study, error) = await LoadStudyForWriteAsync(studyId);
                if (error != null) return error;

                if (request.AppointmentId is Guid aid && aid != Guid.Empty)
                {
                    var appt = await _context.Appointments
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(a => a.AppointmentId == aid);
                    if (appt == null)
                        return NotFound(new { success = false, error = "Appointment not found." });
                    var apptBlock = EnsureHospitalAccess(appt.HospitalId);
                    if (apptBlock != null) return apptBlock;

                    study!.AppointmentId = appt.AppointmentId;
                    if (request.PatientId == null && appt.PatientId != Guid.Empty)
                        study.PatientId = appt.PatientId;
                }

                if (request.PatientId is Guid pid && pid != Guid.Empty)
                {
                    var patient = await _context.Patients
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(p => p.PatientId == pid);
                    if (patient == null)
                        return NotFound(new { success = false, error = "Patient not found." });
                    var pBlock = EnsureHospitalAccess(patient.HospitalId);
                    if (pBlock != null) return pBlock;

                    study!.PatientId = patient.PatientId;
                }

                study!.MatchStatus = ImagingStudyMatchStatus.ManuallyAssigned;

                // Propagate the appointment to the study's assets so the Reporting DICOM viewer
                // (which queries StudyAssets by AppointmentId) can find them.
                if (study.AppointmentId != null)
                {
                    var studyAssets = await _context.StudyAssets
                        .Where(a => a.ImagingStudyId == studyId && a.AppointmentId == null)
                        .ToListAsync();
                    foreach (var asset in studyAssets)
                    {
                        asset.AppointmentId = study.AppointmentId;
                    }

                    // The study's report moves with its images: key it to the visit
                    // (and the study's service line) so the visit's Reporting page
                    // finds it instead of starting a second report for the same
                    // images. It keeps its ImagingStudyId link too. Skipped when the
                    // visit already has a report for that study.
                    var studyReports = await _context.DiagnosticReports
                        .IgnoreQueryFilters()
                        .Where(r => r.ImagingStudyId == study.Id && r.HospitalId == study.HospitalId
                                 && r.AppointmentId == null && r.DeletedAt == null)
                        .ToListAsync();
                    foreach (var rep in studyReports)
                    {
                        var svcId = study.AppointmentServiceId;
                        var visitHasOne = await _context.DiagnosticReports
                            .IgnoreQueryFilters()
                            .AnyAsync(r => r.AppointmentId == study.AppointmentId && r.DeletedAt == null
                                        && (svcId == null || r.AppointmentServiceId == svcId));
                        if (visitHasOne) continue;
                        rep.AppointmentId = study.AppointmentId;
                        rep.AppointmentServiceId = svcId;
                        rep.UpdatedAt = DateTime.UtcNow;
                    }
                }

                await _context.SaveChangesAsync(default);

                return Ok(new
                {
                    success = true,
                    data = new { imagingStudyId = study.Id, study.PatientId, study.AppointmentId, study.MatchStatus },
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_ASSIGN_FAILURE: {ex.Message}" });
            }
        }

        [HttpDelete("studies/{studyId:guid}")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> DeleteStudy(Guid studyId)
        {
            try
            {
                var (study, error) = await LoadStudyForWriteAsync(studyId);
                if (error != null) return error;

                // Only PACS-only studies are deletable here. A study linked to an
                // appointment shares its assets with that visit (asset carries both
                // FKs), so deleting it would wipe the visit's imaging — manage those
                // through the appointment instead.
                if (study!.AppointmentId != null)
                    return BadRequest(new { success = false, error = "This study is linked to an appointment; manage its imaging from the appointment instead." });

                // A signed report (Preliminary, Final or Addended) is a medical
                // record: never delete it, and never delete the study under it.
                var hasSignedReport = await _context.DiagnosticReports
                    .IgnoreQueryFilters()
                    .AnyAsync(r => r.ImagingStudyId == study.Id
                                && r.HospitalId == study.HospitalId
                                && r.Status != ReportStatuses.Draft);
                if (hasSignedReport)
                    return Conflict(new { success = false, code = "STUDY_HAS_SIGNED_REPORT", error = "This study has a signed report, so it can't be deleted." });

                var assets = await _context.StudyAssets
                    .IgnoreQueryFilters()
                    .Where(a => a.ImagingStudyId == study.Id)
                    .Include(a => a.Slices)
                    .ToListAsync();

                // Every blob this study owns: original assets + extracted slices +
                // thumbnails. Stored URLs are raw blob URLs (not CDN), so deleting
                // by URL is precise regardless of the folder convention.
                var urls = new List<string>();
                foreach (var a in assets)
                {
                    if (!string.IsNullOrWhiteSpace(a.BlobUrl)) urls.Add(a.BlobUrl);
                    foreach (var s in a.Slices)
                    {
                        if (!string.IsNullOrWhiteSpace(s.BlobUrl))
                        {
                            urls.Add(s.BlobUrl);
                            // Raw HTJ2K progressive frame lives at the slice path
                            // with a .jhc extension (best-effort: not every slice
                            // has one; a missing-blob delete is a harmless no-op).
                            var frame = FrameUrlFromSlice(s.BlobUrl);
                            if (frame != null) urls.Add(frame);
                            // Progressive preview JPEG sits beside the slice (_prev.jpg).
                            var preview = _1Rad.Infrastructure.Services.DicomExtractionService.PreviewUrlFromSlice(s.BlobUrl);
                            if (preview != null) urls.Add(preview);
                        }
                        if (!string.IsNullOrWhiteSpace(s.ThumbnailUrl)) urls.Add(s.ThumbnailUrl);
                    }
                }

                // Best-effort blob deletion with bounded concurrency. A transient
                // blob failure must not block the DB cleanup (a re-run finishes it).
                var deleted = 0;
                for (int i = 0; i < urls.Count; i += 16)
                {
                    var batch = urls.Skip(i).Take(16).Select(async u =>
                    {
                        try { await _blobService.DeleteFileAsync(u, "dicom-files"); System.Threading.Interlocked.Increment(ref deleted); }
                        catch { /* best-effort; orphaned blob is harmless */ }
                    });
                    await Task.WhenAll(batch);
                }

                // DB cleanup: the study's unsigned DRAFT reports (NoAction FK;
                // signed ones were refused above) → assets (cascade deletes their
                // slices) → the study itself.
                var reports = await _context.DiagnosticReports
                    .IgnoreQueryFilters()
                    .Where(r => r.ImagingStudyId == study.Id && r.Status == ReportStatuses.Draft)
                    .ToListAsync();
                if (reports.Count > 0) _context.DiagnosticReports.RemoveRange(reports);
                _context.StudyAssets.RemoveRange(assets);
                _context.ImagingStudies.Remove(study);
                await _context.SaveChangesAsync(default);
                _storage.Invalidate(study.HospitalId);

                return Ok(new
                {
                    success = true,
                    data = new { imagingStudyId = study.Id, deletedAssets = assets.Count, deletedBlobs = deleted },
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_DELETE_FAILURE: {ex.Message}" });
            }
        }

        // Export = the original uploaded files for download (e.g. before a
        // post-grace auto-delete). A GET, so it stays available during the PACS
        // read-only grace window.
        [HttpGet("studies/{studyId:guid}/export")]
        [RequiresModule(ModuleConstants.Pacs)]
        public async Task<IActionResult> ExportStudy(Guid studyId)
        {
            try
            {
                var study = await _context.ImagingStudies
                    .FirstOrDefaultAsync(s => s.Id == studyId);
                if (study == null)
                    return NotFound(new { success = false, error = "Imaging study not found." });

                var assets = await _context.StudyAssets
                    .Where(a => a.ImagingStudyId == study.Id)
                    .OrderByDescending(a => a.UploadedAt)
                    .ToListAsync();

                var files = assets.Select(a => new
                {
                    assetId = a.Id,
                    fileName = a.FileName,
                    fileType = a.FileType,
                    downloadUrl = ToCdn(a.BlobUrl),
                }).ToList();

                return Ok(new
                {
                    success = true,
                    data = new { imagingStudyId = study.Id, patientName = study.PatientName, files },
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, error = $"STUDY_EXPORT_FAILURE: {ex.Message}" });
            }
        }

        [HttpGet("proxy-asset")]
        [HttpHead("proxy-asset")]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        public async Task<IActionResult> ProxyAsset([FromQuery] string url, [FromQuery] long? exp, [FromQuery] string? sig)
        {
            try
            {
                if (string.IsNullOrEmpty(url)) return BadRequest("URL is required");

                // Security check: only proxy our own storage. Accept the configured
                // storage host (Storage:PublicBaseUrl — e.g. the self-hosted MinIO
                // endpoint) and, for back-compat, any of our legacy Azure accounts
                // ("1radstorage", "1radstorageprod", …).
                var storageBase = _configuration["Storage:PublicBaseUrl"]
                                  ?? _configuration["Storage:Minio:PublicBaseUrl"];
                var isOwnStorage =
                    (!string.IsNullOrWhiteSpace(storageBase) &&
                     url.StartsWith(storageBase!.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    || (url.Contains("1radstorage") && url.Contains(".blob.core.windows.net"));
                if (!isOwnStorage)
                    return BadRequest("Unauthorized asset origin");

                // Authorization. This endpoint is [AllowAnonymous] because the
                // DICOM viewer fetches slices with no Bearer and the public
                // tracking page renders branding with no session — but it must
                // NOT be an open account-wide reader. A request is authorized if:
                //   • it carries a valid signature for this exact blob (the
                //     capability the backend minted for an already-authorized
                //     viewer), OR
                //   • it carries a Bearer whose user is entitled to the blob's
                //     hospital (the apiClient download/fallback paths), OR
                //   • the blob is in an intentionally-public branding container.
                // Anything else (anonymous, no signature, PHI container) is denied.
                var container = ContainerOf(url);
                var signed = exp.HasValue && !string.IsNullOrEmpty(sig) && _signer.Validate(url, exp.Value, sig);
                var open = OpenProxyContainers.Contains(container, StringComparer.OrdinalIgnoreCase);
                if (!(signed || open || IsBearerEntitledToBlob(url)))
                    return StatusCode(StatusCodes.Status403Forbidden, "Asset access requires a valid signature or authorization.");

                // Use Uri to strip query parameters for extension checking
                var cleanPath = new Uri(url).AbsolutePath;
                var contentType = cleanPath.ToLower().EndsWith(".zip") ? "application/zip" : 
                                  cleanPath.ToLower().EndsWith(".pdf") ? "application/pdf" : 
                                  cleanPath.ToLower().EndsWith(".png") ? "image/png" :
                                  cleanPath.ToLower().EndsWith(".jpg") || cleanPath.ToLower().EndsWith(".jpeg") ? "image/jpeg" :
                                  "application/octet-stream";

                if (Request.Method == "HEAD")
                {
                    // For HEAD requests, we don't want to download the whole blob
                    // We just want to confirm it exists and get its metadata if possible
                    return Ok(); 
                }

                var stream = await _blobService.DownloadFileAsync(url);
                return File(stream, contentType, Path.GetFileName(cleanPath), true); // enableRangeProcessing: true for large files
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"Proxy failure: {ex.Message}");
            }
        }
    }

    public class StudyUploadRequest
    {
        public Guid AppointmentId { get; set; }
        // Multi-service rollout (step 7). Optional — when supplied, the
        // resulting StudyAsset is stamped against this specific service
        // line so a multi-modality visit's CT images attach to the CT
        // service (and so the right report opens against the right
        // images). NULL = legacy behaviour, asset only tracks the parent
        // appointment.
        public Guid? AppointmentServiceId { get; set; }
        public IFormFile File { get; set; }
    }

    public class SasUploadTokenRequest
    {
        public Guid AppointmentId { get; set; }
        // Multi-service rollout — when the technician's workspace is
        // scoped to a specific AppointmentService line, the client
        // forwards the FK here so the eventual /upload-complete call
        // can stamp it on StudyAsset. We don't persist anything at
        // token time (no DB row created yet) but accepting the field
        // keeps model binding clean and avoids "unknown field" warnings.
        public Guid? AppointmentServiceId { get; set; }
        public string FileName { get; set; } = string.Empty;
        public long FileSize { get; set; }
        public string? ContentType { get; set; }
    }

    public class InstanceUploadSasRequest
    {
        public Guid AppointmentId { get; set; }
        public int Count { get; set; }
    }

    public class InstanceUploadRegisterRequest
    {
        public Guid AssetId { get; set; }
        public Guid AppointmentId { get; set; }
        public Guid? AppointmentServiceId { get; set; }
        // The PublicReadUrls of the staged instance blobs the bridge uploaded.
        public List<string> InstanceUrls { get; set; } = new();
    }

    public class SasUploadCompleteRequest
    {
        public Guid AssetId { get; set; }
        public Guid AppointmentId { get; set; }
        // Multi-service rollout (step 7) — see StudyUploadRequest.AppointmentServiceId.
        public Guid? AppointmentServiceId { get; set; }
        public string BlobPath { get; set; } = string.Empty;
        public string ContainerName { get; set; } = string.Empty;
        public string PublicReadUrl { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long? ActualSize { get; set; } // optional integrity check hint
    }

    // ── Cloud PACS-only (appointment-free) ingestion DTOs ───────────────────

    public class StudyRegisterRequest
    {
        // Supplied by the web Upload Center at upload time; null for bridge
        // pushes (extraction discovers it later and refines the study).
        public string? StudyInstanceUID { get; set; }
        public string? PatientName { get; set; }
        public string? DicomPatientId { get; set; }
        public string? AccessionNumber { get; set; }
        public string? Modality { get; set; }
        public DateTime? StudyDate { get; set; }
        public string? StudyDescription { get; set; }
        // web-upload | bridge | api-upload. Defaults to web-upload.
        public string? Source { get; set; }
    }

    public class StudyUploadTokenRequest
    {
        public string FileName { get; set; } = string.Empty;
        public long FileSize { get; set; }
        public string? ContentType { get; set; }
    }

    public class StudyUploadCompleteRequest
    {
        public Guid AssetId { get; set; }
        public string BlobPath { get; set; } = string.Empty;
        public string ContainerName { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long? ActualSize { get; set; }
    }

    public class StudyInstanceSasRequest
    {
        public int Count { get; set; }
    }

    public class StudyInstanceRegisterRequest
    {
        public Guid AssetId { get; set; }
        public List<string> InstanceUrls { get; set; } = new();
    }

    public class StudyShareCreateRequest
    {
        /// <summary>REFERRER, ANYONE or OUTSIDE (see StudySharePurpose).</summary>
        public string? Purpose { get; set; }
        public string? RecipientName { get; set; }
        public string? RecipientMobile { get; set; }
        public bool? IncludeReport { get; set; }
        public bool? IncludePictures { get; set; }
        public bool? IncludeHistory { get; set; }
        /// <summary>Hours the link works for. 0 = until stopped. Default 7 days.</summary>
        public int? ExpiresInHours { get; set; }
        public bool? RequirePin { get; set; }
    }

    public class OutsideReportRequest
    {
        public string? Findings { get; set; }
        public string? Impression { get; set; }
        public string? Advice { get; set; }
    }

    public class OutsideSignRequest
    {
        public string? SignerName { get; set; }
        /// <summary>Qualification and registration number, as it should print under the name.</summary>
        public string? Credentials { get; set; }
    }

    public class StudyAssignRequest
    {
        public Guid? PatientId { get; set; }
        public Guid? AppointmentId { get; set; }
    }

    // ── Multipart (parallel) direct-upload DTOs ──────────────────────────────
    public class MultipartInitiateRequest
    {
        // The blob path minted by /upload-token ("{hospitalId:N}/...") — reused
        // so the assembled object lands exactly where /upload-complete expects.
        public string BlobPath { get; set; } = string.Empty;
        public string ContainerName { get; set; } = string.Empty;
        public int PartCount { get; set; }
        public long? FileSize { get; set; }       // for the advisory cap + SAS lifetime
        public string? ContentType { get; set; }
    }

    public class MultipartCompletePartDto
    {
        public int PartNumber { get; set; }       // 1-based
        public string ETag { get; set; } = string.Empty;  // from the part PUT response
    }

    public class MultipartCompleteRequest
    {
        public string BlobPath { get; set; } = string.Empty;
        public string ContainerName { get; set; } = string.Empty;
        public string UploadId { get; set; } = string.Empty;
        public List<MultipartCompletePartDto> Parts { get; set; } = new();

        // Optional binding context. When present, this call ALSO creates the
        // StudyAsset row (merged finalize) — the object is assembled here, so
        // existence is guaranteed — letting the client skip the separate
        // /upload-complete round-trip. Omit for the legacy two-call flow.
        public Guid? AssetId { get; set; }
        public Guid? AppointmentId { get; set; }       // appointment-owned upload
        public Guid? ImagingStudyId { get; set; }      // study-owned upload
        public Guid? AppointmentServiceId { get; set; }
        public string? FileName { get; set; }
    }

    public class MultipartAbortRequest
    {
        public string BlobPath { get; set; } = string.Empty;
        public string ContainerName { get; set; } = string.Empty;
        public string UploadId { get; set; } = string.Empty;
    }
}
