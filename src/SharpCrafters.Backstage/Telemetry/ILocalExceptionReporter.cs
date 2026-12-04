// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using SharpCrafters.Backstage.Extensibility;
using System;

namespace SharpCrafters.Backstage.Telemetry;

/// <summary>
/// Writes local crash reports. A local crash report is a text file in the crash report directory. It is meant for the
/// user and for support, and it is not telemetry.
/// </summary>
/// <remarks>
/// A report contains a header that describes the application, the runtime, the operating system, the process and the
/// thread. It also contains the exception, the loader exceptions of a <see cref="System.Reflection.ReflectionTypeLoadException"/>,
/// and the call stack of the code that writes the report. Sensitive data is removed from the report.
/// </remarks>
public interface ILocalExceptionReporter : IBackstageService
{
    /// <summary>
    /// Writes a local crash report for an exception and returns the path of the report file.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns>The path of the report file.</returns>
    /// <remarks>
    /// This method writes the report for any exception. It does not classify the exception, and it does not log it.
    /// It throws an exception when the report file cannot be written.
    /// </remarks>
    string WriteReport( Exception exception );
}
