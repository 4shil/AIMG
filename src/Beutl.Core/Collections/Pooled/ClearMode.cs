namespace Beutl.Collections.Pooled;

// src/Avalonia.Base/Collections/Pooled/ClearMode.cs
public enum ClearMode
{
    /// <summary>
    /// <para><code>Auto</code> has different behavior depending on the host project's target framework.</para>
    /// <para>.NET Core 2.1: Reference types and value types that contain reference types are cleared
    /// when the internal arrays are returned to the pool. Value types that do not contain reference
    /// types are not cleared when returned to the pool.</para>
