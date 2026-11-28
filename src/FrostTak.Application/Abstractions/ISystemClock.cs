namespace FrostTak.Application.Abstractions;

/// <summary>Injectable wall clock, so time-dependent logic stays testable.</summary>
public interface ISystemClock
{
    DateTimeOffset UtcNow { get; }
}
