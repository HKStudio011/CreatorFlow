namespace CreatorFlow.Core.Media;

/// <summary>Reads media metadata needed by timeline and export operations.</summary>
public interface IMediaProbe
{
    /// <summary>Returns the media duration in seconds.</summary>
    Task<double> GetDurationAsync(string absolutePath, CancellationToken cancellationToken = default);
}
