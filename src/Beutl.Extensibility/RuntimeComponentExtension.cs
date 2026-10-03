using System.Runtime.CompilerServices;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Extensibility;

/// <summary>
/// Has Beutl install software that the package needs and does not contain, such as a command-line tool. The settings list it with the
/// software of Beutl itself, where users install, update and remove it, and the title bar shows its installation.
/// </summary>
/// <remarks>
