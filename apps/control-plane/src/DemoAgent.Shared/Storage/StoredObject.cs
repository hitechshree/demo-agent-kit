namespace DemoAgent.Shared.Storage;

/// <summary>One object as listed by <see cref="IObjectStore.ListAsync"/>.</summary>
public sealed record StoredObject(string Key, long Size, DateTimeOffset LastModified);
