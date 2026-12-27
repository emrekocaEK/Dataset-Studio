using DatasetStudio.Application.Abstractions;

namespace DatasetStudio.Infrastructure.Configuration;

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
