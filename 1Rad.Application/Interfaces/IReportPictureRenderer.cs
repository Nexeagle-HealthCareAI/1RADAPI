namespace _1Rad.Application.Interfaces;

/// <summary>
/// Turns a stored DICOM picture into a JPEG for the report (on screen, on paper
/// and on the shared page). Unlike <see cref="IKeyImageRenderer"/> nothing is
/// blacked out: the report already carries the patient's name.
/// </summary>
public interface IReportPictureRenderer
{
    /// <param name="windowCenter">Brightness the doctor chose; null uses the picture's own.</param>
    Task<byte[]?> RenderAsync(string dicomBlobUrl, int frameIndex, int maxDim, double? windowCenter, double? windowWidth, CancellationToken ct);
}
