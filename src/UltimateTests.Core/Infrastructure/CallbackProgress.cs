namespace UltimateTests.Core.Infrastructure;

/// <summary>Synchronous <see cref="IProgress{T}"/>; the consumer decides how to marshal to a UI thread.</summary>
public sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
{
    public static readonly IProgress<T> None = new CallbackProgress<T>(_ => { });

    public void Report(T value) => callback(value);
}
