using _1Rad.Application.Interfaces;
using _1Rad.Infrastructure.Interop;
using Microsoft.Extensions.Logging;

namespace _1Rad.Infrastructure.Services;

/// <summary>
/// Renders a stored DICOM picture to a JPEG for the report (see
/// <see cref="IReportPictureRenderer"/>), through the same pixel path as the
/// DICOMweb "rendered" endpoint (<see cref="DicomRenderer"/>).
/// </summary>
public class ReportPictureRenderer : IReportPictureRenderer
{
    private readonly IBlobService _blob;
    private readonly ILogger<ReportPictureRenderer> _logger;

    public ReportPictureRenderer(IBlobService blob, ILogger<ReportPictureRenderer> logger)
    {
        _blob = blob;
        _logger = logger;
    }

    public async Task<byte[]?> RenderAsync(string dicomBlobUrl, int frameIndex, int maxDim, double? windowCenter, double? windowWidth, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dicomBlobUrl)) return null;
        try
        {
            byte[] bytes;
            await using (var stream = await _blob.DownloadFileAsync(dicomBlobUrl))
            using (var ms = new MemoryStream())
            {
                await stream.CopyToAsync(ms, ct);
                bytes = ms.ToArray();
            }
            var useWindow = windowCenter.HasValue && windowWidth is double w && w > 0;
            return DicomRenderer.Render(bytes, Math.Max(0, frameIndex),
                new DicomRenderer.RenderOptions("image/jpeg", 90, maxDim, maxDim,
                    useWindow ? windowCenter : null, useWindow ? windowWidth : null));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[REPORT_PICTURE] render failed");
            return null;
        }
    }
}
