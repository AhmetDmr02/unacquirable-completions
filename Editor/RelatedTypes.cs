using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
#if !TEST
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Text;
#endif

namespace UnacquirableCompletions
{
    internal static class RelatedTypes
    {
        private const int MaxMembersPerType = 40;
        private const int SecondHopPenalty = 1_000_000;
        private const string Intro = "// Declarations from elsewhere in this project (members only, bodies omitted):\n";

        private static readonly SymbolDisplayFormat s_typeName = new SymbolDisplayFormat(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

        private static readonly SymbolDisplayFormat s_member = new SymbolDisplayFormat(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            memberOptions: SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeModifiers
                | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters
                | SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeConstantValue,
            parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName
                | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue,
            propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

        public static string Build(SemanticModel model, SyntaxNode root, TextSpan window, int caret, int budget, CancellationToken ct)
        {
            if (model == null || root == null || budget <= Intro.Length) return null;
            caret = Math.Max(0, Math.Min(caret, root.FullSpan.End));

            var nearest = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
            foreach (SimpleNameSyntax name in root.DescendantNodes(window).OfType<SimpleNameSyntax>())
            {
                ct.ThrowIfCancellationRequested();
                SymbolInfo info = model.GetSymbolInfo(name, ct);
                ISymbol symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                int distance = Math.Abs(name.SpanStart - caret);
                foreach (ITypeSymbol type in TypesOf(symbol))
                    Note(type, distance, nearest, 0);
            }

            INamedTypeSymbol enclosing = EnclosingType(model, caret, ct);

            //types used by the members of the types above (enum values, return types) rank after every direct use
            var direct = nearest.ToList();
            if (enclosing != null) direct.Add(new KeyValuePair<ISymbol, int>(enclosing, 0));
            foreach (KeyValuePair<ISymbol, int> entry in direct)
            {
                var type = (INamedTypeSymbol)entry.Key;
                bool own = SymbolEqualityComparer.Default.Equals(type, enclosing);
                foreach (ISymbol member in Members(type, includePrivate: own))
                    foreach (ITypeSymbol used in TypesOf(member))
                        Note(used, SecondHopPenalty + entry.Value, nearest, 0);
            }

            string enclosingBlock = null;
            int usedChars = Intro.Length;

            if (enclosing != null)
            {
                //members of the class being edited that sit outside what the model already sees
                List<ISymbol> hidden = Members(enclosing, includePrivate: true)
                    .Where(m => !m.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == root.SyntaxTree && window.IntersectsWith(r.Span)))
                    .ToList();
                if (hidden.Count > 0)
                {
                    string candidate = Render(enclosing, hidden, "other members of the class being edited");
                    if (usedChars + candidate.Length <= budget)
                    {
                        enclosingBlock = candidate;
                        usedChars += candidate.Length;
                    }
                }
                nearest.Remove(enclosing);
            }

            // Pick external types in proximity order so the closest declarations win the budget,
            // stopping once remaining budget cannot fit another type header (~32 chars) instead
            // of calling expensive ToDisplayString() on dozens of out-of-budget 2nd-hop symbols.
            var selectedExternal = new List<(string SortKey, string Block)>();
            foreach (INamedTypeSymbol type in nearest
                .OrderBy(p => p.Value)
                .ThenBy(p => p.Key.Name, StringComparer.Ordinal)
                .Select(p => p.Key)
                .Cast<INamedTypeSymbol>())
            {
                if (budget - usedChars < 32) break;
                ct.ThrowIfCancellationRequested();
                if (FullyVisible(type, root.SyntaxTree, window)) continue;
                List<ISymbol> members = Members(type, includePrivate: false).ToList();
                string label = FileLabel(type);
                string block = Render(type, members, label);
                if (usedChars + block.Length > budget) continue;

                usedChars += block.Length;
                selectedExternal.Add((label + "|" + type.Name, block));
            }

            if (enclosingBlock == null && selectedExternal.Count == 0)
                return null;

            // Emit the chosen external blocks in deterministic canonical order so cursor movement
            // or re-typing an already-included symbol doesn't shuffle block order at token #0 and
            // invalidate the LLM's entire prompt KV cache.
            selectedExternal.Sort((a, b) => StringComparer.Ordinal.Compare(a.SortKey, b.SortKey));

            var sb = new StringBuilder(usedChars + 2);
            sb.Append(Intro);
            if (enclosingBlock != null) sb.Append(enclosingBlock);
            foreach (var item in selectedExternal)
                sb.Append(item.Block);
            return sb.Append('\n').ToString();
        }

        private static IEnumerable<ITypeSymbol> TypesOf(ISymbol symbol)
        {
            switch (symbol)
            {
                case ITypeSymbol t:
                    yield return t;
                    break;
                case IFieldSymbol f:
                    yield return f.Type;
                    yield return f.ContainingType;
                    break;
                case IPropertySymbol p:
                    yield return p.Type;
                    yield return p.ContainingType;
                    break;
                case IEventSymbol e:
                    yield return e.Type;
                    yield return e.ContainingType;
                    break;
                case ILocalSymbol l:
                    yield return l.Type;
                    break;
                case IParameterSymbol p:
                    yield return p.Type;
                    break;
                case IMethodSymbol m:
                    yield return m.ReturnType;
                    yield return m.ContainingType;
                    foreach (IParameterSymbol parameter in m.Parameters)
                        yield return parameter.Type;
                    break;
            }
        }

        private static void Note(ITypeSymbol type, int distance, Dictionary<ISymbol, int> nearest, int depth)
        {
            if (type == null || depth > 3) return;
            switch (type)
            {
                case IArrayTypeSymbol array:
                    Note(array.ElementType, distance, nearest, depth + 1);
                    return;
                case INamedTypeSymbol named:
                    foreach (ITypeSymbol argument in named.TypeArguments)
                        Note(argument, distance, nearest, depth + 1);
                    INamedTypeSymbol definition = named.OriginalDefinition;
                    if (!IsUserType(definition)) return;
                    if (nearest.TryGetValue(definition, out int known) && known <= distance) return;
                    nearest[definition] = distance;
                    return;
            }
        }

        private static bool IsUserType(INamedTypeSymbol type)
        {
            switch (type.TypeKind)
            {
                case TypeKind.Class:
                case TypeKind.Struct:
                case TypeKind.Interface:
                case TypeKind.Enum:
                    return type.Locations.Any(l => l.IsInSource);
                default:
                    return false;
            }
        }

        private static INamedTypeSymbol EnclosingType(SemanticModel model, int caret, CancellationToken ct)
        {
            ISymbol symbol = model.GetEnclosingSymbol(caret, ct);
            INamedTypeSymbol type = symbol as INamedTypeSymbol ?? symbol?.ContainingType;
            return type != null && IsUserType(type) ? type : null;
        }

        private static bool FullyVisible(INamedTypeSymbol type, SyntaxTree tree, TextSpan window)
            => type.DeclaringSyntaxReferences.All(r => r.SyntaxTree == tree && window.Contains(r.Span));

        private static IEnumerable<ISymbol> Members(INamedTypeSymbol type, bool includePrivate)
        {
            return type.GetMembers()
                .Where(m => !m.IsImplicitlyDeclared && m.Locations.Any(l => l.IsInSource))
                .Where(m => includePrivate || type.TypeKind == TypeKind.Interface || IsVisibleOutside(m.DeclaredAccessibility))
                .Where(IsListedMember)
                .OrderBy(m => m.Locations[0].SourceTree?.FilePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.Locations[0].SourceSpan.Start);
        }

        private static bool IsVisibleOutside(Accessibility accessibility)
            => accessibility != Accessibility.Private && accessibility != Accessibility.NotApplicable;

        private static bool IsListedMember(ISymbol member)
        {
            switch (member)
            {
                case IFieldSymbol _:
                case IPropertySymbol _:
                case IEventSymbol _:
                    return true;
                case IMethodSymbol method:
                    return method.MethodKind == MethodKind.Ordinary
                        || method.MethodKind == MethodKind.Constructor
                        || method.MethodKind == MethodKind.UserDefinedOperator
                        || method.MethodKind == MethodKind.Conversion;
                default:
                    return false;
            }
        }

        private static string Render(INamedTypeSymbol type, List<ISymbol> members, string label)
        {
            var sb = new StringBuilder();
            sb.Append("// ").Append(label).Append('\n');
            sb.Append("// ").Append(Header(type)).Append('\n');
            sb.Append("// {\n");

            if (type.TypeKind == TypeKind.Enum)
            {
                sb.Append("//     ").Append(string.Join(", ", members.OfType<IFieldSymbol>().Select(f => f.Name))).Append('\n');
            }
            else
            {
                foreach (ISymbol member in members.Take(MaxMembersPerType))
                {
                    string text = member.ToDisplayString(s_member);
                    sb.Append("//     ").Append(text);
                    if (!(member is IPropertySymbol)) sb.Append(';');
                    sb.Append('\n');
                }
                if (members.Count > MaxMembersPerType) sb.Append("//     ...\n");
            }

            sb.Append("// }\n");
            return sb.ToString();
        }

        private static string Header(INamedTypeSymbol type)
        {
            var sb = new StringBuilder();
            string access = AccessibilityKeyword(type.DeclaredAccessibility);
            if (access.Length > 0) sb.Append(access).Append(' ');

            if (type.TypeKind == TypeKind.Class)
            {
                if (type.IsStatic) sb.Append("static ");
                else if (type.IsAbstract) sb.Append("abstract ");
                else if (type.IsSealed) sb.Append("sealed ");
            }

            sb.Append(KindKeyword(type)).Append(' ').Append(type.ToDisplayString(s_typeName));

            var bases = new List<string>();
            if (type.TypeKind == TypeKind.Class && type.BaseType != null && type.BaseType.SpecialType != SpecialType.System_Object)
                bases.Add(type.BaseType.ToDisplayString(s_typeName));
            if (type.TypeKind != TypeKind.Enum)
                bases.AddRange(type.Interfaces.Select(i => i.ToDisplayString(s_typeName)));
            if (bases.Count > 0) sb.Append(" : ").Append(string.Join(", ", bases));
            return sb.ToString();
        }

        private static string KindKeyword(INamedTypeSymbol type)
        {
            switch (type.TypeKind)
            {
                case TypeKind.Struct: return type.IsRecord ? "record struct" : "struct";
                case TypeKind.Interface: return "interface";
                case TypeKind.Enum: return "enum";
                default: return type.IsRecord ? "record" : "class";
            }
        }

        private static string AccessibilityKeyword(Accessibility accessibility)
        {
            switch (accessibility)
            {
                case Accessibility.Public: return "public";
                case Accessibility.Internal: return "internal";
                case Accessibility.Protected: return "protected";
                case Accessibility.ProtectedOrInternal: return "protected internal";
                case Accessibility.ProtectedAndInternal: return "private protected";
                case Accessibility.Private: return "private";
                default: return string.Empty;
            }
        }

        private static string FileLabel(INamedTypeSymbol type)
        {
            string path = type.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath;
            return string.IsNullOrEmpty(path) ? type.Name : Path.GetFileName(path);
        }

#if !TEST
        private const int TimeoutMs = 400;

        public static Document TryGetDocument(ITextSnapshot snapshot)
        {
            try
            {
                return snapshot.GetOpenDocumentInCurrentContextWithChanges();
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogException("Context", ex);
                return null;
            }
            catch (ArgumentException ex)
            {
                Logger.LogException("Context", ex);
                return null;
            }
        }

        public static async Task<string> TryBuildAsync(Document document, TextSpan window, int caret, int budget, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            using (var timeout = new CancellationTokenSource(TimeoutMs))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token))
            {
                try
                {
                    SemanticModel model = await document.GetSemanticModelAsync(linked.Token).ConfigureAwait(false);
                    SyntaxNode root = await document.GetSyntaxRootAsync(linked.Token).ConfigureAwait(false);
                    string context = Build(model, root, window, caret, budget, linked.Token);
                    Logger.Log("Context", $"related types: {context?.Length ?? 0}ch in {sw.ElapsedMilliseconds}ms");
                    return context;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    Logger.Log("Context", $"related types skipped: compiler took over {TimeoutMs}ms");
                    return null;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    //context is optional, so a compiler hiccup must not cost the suggestion
                    Logger.LogException("Context", ex);
                    return null;
                }
            }
        }
#endif
    }
}
