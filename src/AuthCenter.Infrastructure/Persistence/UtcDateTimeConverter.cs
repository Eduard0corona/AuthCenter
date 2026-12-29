using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AuthCenter.Infrastructure.Persistence;

/// <summary>Reads the dates as UTC. What is written, and the type of the column, stay as they are.</summary>
public sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
    value => value,
    value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
