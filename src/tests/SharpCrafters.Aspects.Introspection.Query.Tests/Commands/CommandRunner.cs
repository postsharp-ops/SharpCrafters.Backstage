// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

using SharpCrafters.Aspects.Introspection.Query.Commands;
using Spectre.Console;
using Spectre.Console.Cli;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace SharpCrafters.Aspects.Introspection.Query.Tests.Commands;

/// <summary>
/// Runs the <c>introspect</c> commands in the process, as the command line of a tool would.
/// </summary>
internal static class CommandRunner
{
    public static (int ExitCode, string Output, string Error) Run(
        string workingDirectory,
        IntrospectionProvider provider,
        string[] arguments,
        bool isTerminal = false,
        string? noColor = null,
        string cacheDirectory = "",
        string? input = null,
        bool isErrorTerminal = false )
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var app = new CommandApp();

        app.Configure(
            c =>
            {
                c.ConfigureConsole( AnsiConsole.Create( new AnsiConsoleSettings { Out = new AnsiConsoleOutput( error ), Ansi = AnsiSupport.No } ) );

                IntrospectionCommandFactory.AddIntrospectBranch(
                    c,
                    new IntrospectionCommandOptions(
                        provider,
                        output,
                        error,
                        workingDirectory,
                        isTerminal,
                        n => n == "NO_COLOR" ? noColor : null,
                        cacheDirectory,
                        input == null ? TextReader.Null : new StringReader( input ),
                        input == null )
                    {
                        IsErrorTerminal = isErrorTerminal
                    } );
            } );

        var exitCode = app.Run( new[] { "introspect" }.Concat( arguments ) );

        return (exitCode, output.ToString(), error.ToString());
    }

    /// <summary>
    /// Gets the files that a query of the scope reads, from <c>list files</c>.
    /// </summary>
    public static IReadOnlyList<JsonElement> Files( string workingDirectory, IntrospectionProvider provider, params string[] scope )
    {
        var (exitCode, output, error) = Run( workingDirectory, provider, ["list", "files", .. scope, "--format", "json"] );
        Assert.True( exitCode == 0, error );

        return JsonDocument.Parse( output ).RootElement.GetProperty( "items" ).EnumerateArray().ToList();
    }
}
