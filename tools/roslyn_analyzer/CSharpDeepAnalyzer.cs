// C# Deep Analyzer - Roslyn-based semantic analysis with full symbol resolution
// Usage: dotnet run -- <csfile> [output.json]
// Or compile: dotnet publish -c Release -r win-x64 --self-contained true
//
// Outputs JSON with:
//   symbols: classes, methods, properties, fields (with full FQN)
//   edges: calls, inherits (with callee_in_source, assembly, extension ctx)

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

class CSharpDeepAnalyzer
{
    // Cache BCL references per process to avoid repeated disk reads
    private static ImmutableArray<MetadataReference>? _bclRefs;

    static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: CSharpDeepAnalyzer <csfile> [output.json]");
            Console.Error.WriteLine("       CSharpDeepAnalyzer --build-cache <directory>");
            return 1;
        }

        try
        {
            if (args[0] == "--build-cache")
                return BuildCache(args.Length > 1 ? args[1] : ".");
            if (args[0] == "--project")
            {
                // Check for --filelist argument to avoid command-line length limits
                var outFile = args[1];
                var idx = Array.IndexOf(args, "--filelist");
                string[] csFiles;
                if (idx >= 0 && idx + 1 < args.Length)
                {
                    csFiles = File.ReadAllLines(args[idx + 1])
                        .Where(f => !string.IsNullOrWhiteSpace(f))
                        .ToArray();
                }
                else
                {
                    csFiles = args.Skip(2).ToArray();
                }
                return AnalyzeProject(outFile, csFiles);
            }
            return AnalyzeFile(args[0], args.Length > 1 ? args[1] : null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    static ImmutableArray<MetadataReference> GetBclReferences()
    {
        if (_bclRefs != null)
            return _bclRefs.Value;

        var refs = ImmutableArray.CreateBuilder<MetadataReference>();

        // Use AppContext.BaseDirectory for single-file compatibility
        var runtimeDir = AppContext.BaseDirectory;
        // Fallback to Assembly.Location for non-single-file scenarios
        if (string.IsNullOrEmpty(runtimeDir) || !Directory.Exists(runtimeDir))
        {
            var asmLoc = typeof(object).Assembly.Location;
            runtimeDir = string.IsNullOrEmpty(asmLoc) ? "" : Path.GetDirectoryName(asmLoc)!;
        }

        if (!string.IsNullOrEmpty(runtimeDir) && Directory.Exists(runtimeDir))
        {
            string[] coreAssemblies = {
                "System.Runtime.dll",
                "System.Collections.dll",
                "System.Console.dll",
                "System.Linq.dll",
            };

            foreach (var name in coreAssemblies)
            {
                var path = Path.Combine(runtimeDir, name);
                if (File.Exists(path))
                    refs.Add(MetadataReference.CreateFromFile(path));
            }
        }

        // Always add the core library via typeof(object) — this works even in single-file
        try
        {
            var objAsm = typeof(object).Assembly;
            refs.Add(MetadataReference.CreateFromFile(objAsm.Location));
        }
        catch
        {
            // Fallback: use the assembly directly
        }

        _bclRefs = refs.ToImmutable();
        return _bclRefs.Value;
    }

    static int AnalyzeFile(string csfile, string? outfile)
    {
        if (!File.Exists(csfile))
        {
            Console.Error.WriteLine($"File not found: {csfile}");
            return 1;
        }

        var source = File.ReadAllText(csfile);
        var tree = CSharpSyntaxTree.ParseText(source, path: csfile);

        var compilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(csfile),
            syntaxTrees: new[] { tree },
            references: GetBclReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);

        var fileResult = ExtractFromTree(tree, model);
        // Add line count stat
        var stats = (Dictionary<string, int>)fileResult["stats"];
        stats["lines"] = source.Split('\n').Length;
        fileResult["stats"] = stats;

        var json = JsonSerializer.Serialize(fileResult, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        if (outfile != null)
            File.WriteAllText(outfile, json);
        else
            Console.WriteLine(json);

        return 0;
    }

    static int AnalyzeProject(string outfile, string[] csFiles)
    {
        if (csFiles.Length == 0)
        {
            Console.Error.WriteLine("--project requires at least one source file");
            return 1;
        }

        // Filter to existing files only
        var validFiles = csFiles.Where(File.Exists).ToArray();
        if (validFiles.Length == 0)
        {
            Console.Error.WriteLine("No valid source files found for --project");
            return 1;
        }

        // Create syntax trees for ALL files in the project
        var trees = new List<SyntaxTree>();
        foreach (var f in validFiles)
        {
            var source = File.ReadAllText(f);
            trees.Add(CSharpSyntaxTree.ParseText(source, path: f));
        }

        // Single Compilation with all trees — enables cross-file symbol resolution
        var compilation = CSharpCompilation.Create(
            Path.GetFileNameWithoutExtension(outfile),
            syntaxTrees: trees,
            references: GetBclReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        // Extract from each file using the shared compilation
        var allResults = new List<Dictionary<string, object>>();
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            var fileResult = ExtractFromTree(tree, model);
            allResults.Add(fileResult);
        }

        int totalSymbols = 0, totalEdges = 0;
        foreach (var r in allResults)
        {
            totalSymbols += ((System.Collections.IList)r["symbols"]).Count;
            totalEdges += ((System.Collections.IList)r["edges"]).Count;
        }

        var result = new Dictionary<string, object>
        {
            ["mode"] = "project",
            ["files"] = allResults,
            ["stats"] = new Dictionary<string, int>
            {
                ["files"] = allResults.Count,
                ["symbols"] = totalSymbols,
                ["edges"] = totalEdges,
            }
        };

        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        File.WriteAllText(outfile, json);
        return 0;
    }

    /// <summary>
    /// Extract symbols and edges from a single tree within a project compilation.
    /// Shared by AnalyzeFile (single-tree) and AnalyzeProject (multi-tree).
    /// </summary>
    static Dictionary<string, object> ExtractFromTree(SyntaxTree tree, SemanticModel model)
    {
        var root = tree.GetRoot();
        var filePath = tree.FilePath;

        var symbols = new List<Dictionary<string, object>>();
        var edges = new List<Dictionary<string, object>>();
        var diagnostics = new List<string>();

        foreach (var node in root.DescendantNodes())
        {
            var line = tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;

            switch (node)
            {
                case ClassDeclarationSyntax cls:
                {
                    var symbol = model.GetDeclaredSymbol(cls);
                    var fqn = symbol?.ToDisplayString(SymbolDisplayFormat
                              .FullyQualifiedFormat.WithGlobalNamespaceStyle(
                                  SymbolDisplayGlobalNamespaceStyle.Omitted))
                              ?? GetFullyQualifiedName(cls);

                    symbols.Add(new Dictionary<string, object>
                    {
                        ["kind"] = "class",
                        ["name"] = cls.Identifier.Text,
                        ["line"] = line,
                        ["fqn"] = fqn,
                        ["modifiers"] = cls.Modifiers.Select(m => m.Text).ToList(),
                        ["is_partial"] = cls.Modifiers.Any(m => m.Text == "partial")
                    });

                    if (cls.BaseList != null)
                    {
                        foreach (var bt in cls.BaseList.Types)
                        {
                            var baseSymbol = model.GetSymbolInfo(bt.Type).Symbol;
                            edges.Add(new Dictionary<string, object>
                            {
                                ["relation"] = "inherits",
                                ["source"] = cls.Identifier.Text,
                                ["source_fqn"] = fqn,
                                ["target"] = bt.Type.ToString(),
                                ["target_fqn"] = baseSymbol?.ToDisplayString(SymbolDisplayFormat
                                    .FullyQualifiedFormat.WithGlobalNamespaceStyle(
                                        SymbolDisplayGlobalNamespaceStyle.Omitted)),
                                ["line"] = line,
                            });
                        }
                    }
                    break;
                }

                case MethodDeclarationSyntax method:
                {
                    var fqn = GetFullyQualifiedName(method);
                    var symbol = model.GetDeclaredSymbol(method);

                    symbols.Add(new Dictionary<string, object>
                    {
                        ["kind"] = "method",
                        ["name"] = method.Identifier.Text,
                        ["line"] = line,
                        ["fqn"] = fqn,
                        ["return_type"] = method.ReturnType.ToString(),
                        ["modifiers"] = method.Modifiers.Select(m => m.Text).ToList(),
                        ["is_partial"] = method.Modifiers.Any(m => m.Text == "partial"),
                        ["is_static"] = method.Modifiers.Any(m => m.Text == "static"),
                        ["parent_class"] = GetParentClassName(method)
                    });

                    foreach (var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        var callLine = tree.GetLineSpan(invocation.Span).StartLinePosition.Line + 1;
                        var calleeExpr = invocation.Expression.ToString();

                        var symbolInfo = model.GetSymbolInfo(invocation);
                        var calleeSymbol = symbolInfo.Symbol ?? symbolInfo.CandidateSymbols.FirstOrDefault();

                        var calleeFqn = calleeSymbol?.ToDisplayString(SymbolDisplayFormat
                            .FullyQualifiedFormat.WithGlobalNamespaceStyle(
                                SymbolDisplayGlobalNamespaceStyle.Omitted));

                        bool calleeInSource = calleeSymbol?.Locations.Any(l => l.IsInSource) ?? false;
                        bool isExtension = calleeSymbol is IMethodSymbol ms && ms.IsExtensionMethod;
                        string? calleeAssembly = calleeSymbol?.ContainingAssembly?.Name;

                        edges.Add(new Dictionary<string, object>
                        {
                            ["relation"] = "calls",
                            ["source"] = method.Identifier.Text,
                            ["source_fqn"] = fqn,
                            ["target"] = calleeExpr,
                            ["target_fqn"] = calleeFqn,
                            ["line"] = callLine,
                            ["callee_in_source"] = calleeInSource,
                            ["is_extension"] = isExtension,
                            ["callee_assembly"] = calleeAssembly,
                        });
                    }
                    break;
                }

                case PropertyDeclarationSyntax prop:
                {
                    var fqn = GetFullyQualifiedName(prop);
                    symbols.Add(new Dictionary<string, object>
                    {
                        ["kind"] = "property",
                        ["name"] = prop.Identifier.Text,
                        ["line"] = line,
                        ["fqn"] = fqn,
                        ["type"] = prop.Type?.ToString() ?? "",
                        ["parent_class"] = GetParentClassName(prop)
                    });
                    break;
                }

                case FieldDeclarationSyntax field:
                {
                    var parentClass = GetParentClassName(field);
                    var parentFqn = field.Parent != null ? GetFullyQualifiedName(field.Parent) : "";
                    foreach (var v in field.Declaration.Variables)
                    {
                        var vline = tree.GetLineSpan(v.Span).StartLinePosition.Line + 1;
                        var fullFqn = parentFqn != "" ? $"{parentFqn}.{v.Identifier.Text}" : v.Identifier.Text;
                        symbols.Add(new Dictionary<string, object>
                        {
                            ["kind"] = "field",
                            ["name"] = v.Identifier.Text,
                            ["line"] = vline,
                            ["fqn"] = fullFqn,
                            ["type"] = field.Declaration.Type.ToString(),
                            ["parent_class"] = parentClass
                        });
                    }
                    break;
                }

                case InterfaceDeclarationSyntax iface:
                {
                    var fqn = GetFullyQualifiedName(iface);
                    symbols.Add(new Dictionary<string, object>
                    {
                        ["kind"] = "interface",
                        ["name"] = iface.Identifier.Text,
                        ["line"] = line,
                        ["fqn"] = fqn,
                        ["modifiers"] = iface.Modifiers.Select(m => m.Text).ToList(),
                    });
                    break;
                }

                case EnumDeclarationSyntax enumDecl:
                {
                    var fqn = GetFullyQualifiedName(enumDecl);
                    symbols.Add(new Dictionary<string, object>
                    {
                        ["kind"] = "enum",
                        ["name"] = enumDecl.Identifier.Text,
                        ["line"] = line,
                        ["fqn"] = fqn,
                    });
                    break;
                }

                case StructDeclarationSyntax structDecl:
                {
                    var fqn = GetFullyQualifiedName(structDecl);
                    symbols.Add(new Dictionary<string, object>
                    {
                        ["kind"] = "struct",
                        ["name"] = structDecl.Identifier.Text,
                        ["line"] = line,
                        ["fqn"] = fqn,
                        ["modifiers"] = structDecl.Modifiers.Select(m => m.Text).ToList(),
                    });
                    break;
                }
            }
        }

        return new Dictionary<string, object>
        {
            ["path"] = Path.GetFullPath(filePath),
            ["symbols"] = symbols,
            ["edges"] = edges,
            ["diagnostics"] = diagnostics,
            ["stats"] = new Dictionary<string, int>
            {
                ["symbols"] = symbols.Count,
                ["edges"] = edges.Count,
            }
        };
    }

    static int BuildCache(string directory)
    {
        var csFiles = Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories);
        var cacheDir = Path.Combine(directory, ".roslyn_cache");
        Directory.CreateDirectory(cacheDir);

        var processed = 0;
        var errors = 0;

        foreach (var csfile in csFiles)
        {
            try
            {
                var sha = SHA256.Create();
                var hashBytes = sha.ComputeHash(Encoding.UTF8.GetBytes(csfile));
                var stableHash = BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant()[..16];
                var cacheFile = Path.Combine(cacheDir,
                    $"{Path.GetFileNameWithoutExtension(csfile)}_{stableHash}.json");

                if (File.Exists(cacheFile) &&
                    File.GetLastWriteTimeUtc(cacheFile) >= File.GetLastWriteTimeUtc(csfile))
                {
                    processed++;
                    continue;
                }

                if (AnalyzeFile(csfile, cacheFile) == 0)
                    processed++;
                else
                    errors++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error processing {csfile}: {ex.Message}");
                errors++;
            }
        }

        Console.WriteLine($"Processed {processed}/{csFiles.Length} files, {errors} errors");
        return errors > 0 ? 1 : 0;
    }

    static string GetFullyQualifiedName(SyntaxNode node)
    {
        var parts = new List<string>();
        while (node != null)
        {
            if (node is ClassDeclarationSyntax cls)
                parts.Add(cls.Identifier.Text);
            else if (node is MethodDeclarationSyntax method)
                parts.Add(method.Identifier.Text);
            else if (node is PropertyDeclarationSyntax prop)
                parts.Add(prop.Identifier.Text);
            else if (node is InterfaceDeclarationSyntax iface)
                parts.Add(iface.Identifier.Text);
            else if (node is StructDeclarationSyntax structDecl)
                parts.Add(structDecl.Identifier.Text);
            else if (node is EnumDeclarationSyntax enumDecl)
                parts.Add(enumDecl.Identifier.Text);
            else if (node is NamespaceDeclarationSyntax ns)
                parts.Add(ns.Name.ToString());
            else if (node is FileScopedNamespaceDeclarationSyntax fsNs)
                parts.Add(fsNs.Name.ToString());
            node = node.Parent;
        }
        parts.Reverse();
        return string.Join(".", parts);
    }

    static string? GetParentClassName(SyntaxNode node)
    {
        var parent = node.Parent;
        while (parent != null)
        {
            if (parent is ClassDeclarationSyntax cls)
                return cls.Identifier.Text;
            if (parent is StructDeclarationSyntax st)
                return st.Identifier.Text;
            if (parent is InterfaceDeclarationSyntax iface)
                return iface.Identifier.Text;
            parent = parent.Parent;
        }
        return null;
    }
}