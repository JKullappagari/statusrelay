using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;

namespace StatusRelay.Core.Sources;

/// <summary>
/// Reads one kind of status source and converts it to a <see cref="SourceSnapshot"/>.
/// To support a new kind of source, implement this interface and register it in DI.
/// </summary>
public interface ISourceAdapter
{
    /// <summary>The value used in configuration, for example "statuspage".</summary>
    string Type { get; }

    Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken);
}

/// <summary>Raised when a provider responds but the content cannot be understood.</summary>
public sealed class SourceFormatException(string message, Exception? inner = null) : Exception(message, inner);
