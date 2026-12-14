using Xunit;

namespace TotalRecall.Infrastructure.Tests.Transcripts;

/// <summary>
/// For tests that assert how long work takes. They run with nothing beside them: every test class shares one process,
/// so their SQLite connections queue on the library's process-wide memory-statistics mutex (#213), and a forget of
/// 10,000 chunks that takes about a second alone took minutes in the full run.
/// </summary>
[CollectionDefinition("timed-alone", DisableParallelization = true)]
public sealed class TimedAloneCollection
{
}
