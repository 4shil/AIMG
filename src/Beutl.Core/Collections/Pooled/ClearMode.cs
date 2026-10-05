namespace Beutl.Collections.Pooled;

// src/Avalonia.Base/Collections/Pooled/ClearMode.cs
public enum ClearMode
{
    /// <summary>
    /// <para><code>Auto</code> has different behavior depending on the host project's target framework.</para>
    /// <para>.NET Core 2.1: Reference types and value types that contain reference types are cleared
    /// when the internal arrays are returned to the pool. Value types that do not contain reference
    /// types are not cleared when returned to the pool.</para>
    /// <para>.NET Standard 2.0: All user types are cleared before returning to the pool, in case they
    /// contain reference types.
    /// For .NET Standard, Auto and Always have the same behavior.</para>
    /// </summary>
    Auto = 0,
    /// <summary>
    /// The <para><code>Always</code> setting has the effect of always clearing user types before returning to the pool.
    /// This is the default behavior on .NET Standard.</para><para>You might want to turn this on in a .NET Core project
    /// if you were concerned about sensitive data stored in value types leaking to other pars of your application.</para> 
    /// </summary>
