using System.Reflection;

namespace Playground.App.Core;

/// <summary>The version the build was stamped with: releases pass the tag as <c>-p:Version</c> (see <c>scripts/</c>).</summary>
public static class AppVersion
{
    public static string Current { get; } = Of(typeof(AppVersion).Assembly);

    /// <summary>The informational version without the commit the SDK appends to it.</summary>
    internal static string Of(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
