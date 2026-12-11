using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Store;

/// <summary>Persists <see cref="ProviderId"/> as its lower-case slug.</summary>
public sealed class ProviderIdConverter() : ValueConverter<ProviderId, string>(
    id => id.Value,
    value => new ProviderId(value));
