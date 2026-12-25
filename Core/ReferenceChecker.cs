using System.Collections.Generic;
using System.Linq;
using System.Resources;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace ZeroReferences
{
    /// <summary>
    /// 表示方法刪除作業的結果狀態。
    /// </summary>
    public enum RemoveResult
    {
        /// <summary>所有指定的方法均已成功刪除。</summary>
        Success,
        /// <summary>部分方法刪除成功，部分簽名未找到匹配方法。</summary>
        Partial,
        /// <summary>刪除失敗，未刪除任何方法。</summary>
        Failed
    }

    /// <summary>
    /// 表示掃描到的方法及其在解決方案中的唯一來源位置。
    /// </summary>
    public sealed record MethodResult(
        string Signature,
        string ProjectPath,
        string DocumentPath,
        int SpanStart)
    {
        /// <summary>
        /// 方法名稱所在行號（從 1 起算）。
        /// </summary>
        public int Line { get; init; }

        /// <summary>
        /// 顯示給使用者的完整方法簽名與位置。
        /// </summary>
        public string DisplayName => $"{Signature} [{ProjectPath}: {DocumentPath}:{Line}]";

        /// <summary>
        /// ListBox 直接以此物件為項目，因此回傳顯示名稱。
        /// </summary>
        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// 提供檢查 .NET 解決方案中未參照方法之功能的靜態類別。
    /// 使用 Microsoft.CodeAnalysis (Roslyn) 組合式 API 分析解決方案，
    /// 找出指定存取層級（public / private / protected）且在整個解決方案中沒有被引用的方法（孤兒方法）。
    /// </summary>
    public static class ReferenceChecker
    {
        /// <summary>
        /// 方法簽名顯示格式：包含存取修飾詞、回傳型別、完整型別名稱與參數型別。
        /// 例如：public void MyNamespace.MyClass.MyMethod(int)
        /// </summary>
        private static readonly SymbolDisplayFormat MethodSignatureDisplayFormat = new SymbolDisplayFormat(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            memberOptions: SymbolDisplayMemberOptions.IncludeAccessibility |
                           SymbolDisplayMemberOptions.IncludeType |
                           SymbolDisplayMemberOptions.IncludeContainingType |
                           SymbolDisplayMemberOptions.IncludeExplicitInterface |
                           SymbolDisplayMemberOptions.IncludeParameters,
            parameterOptions: SymbolDisplayParameterOptions.IncludeType |
                              SymbolDisplayParameterOptions.IncludeParamsRefOut,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
                                  SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        /// <summary>
        /// 判斷方法的存取層級是否為本工具要掃描的範圍（public / private / protected）。
        /// 另外一併納入 protected internal 與 private protected。
        /// </summary>
        private static bool ShouldAnalyzeAccessibility(Accessibility accessibility) =>
            accessibility is Accessibility.Public
                or Accessibility.Private
                or Accessibility.Protected
                or Accessibility.ProtectedOrInternal
                or Accessibility.ProtectedAndInternal;

        /// <summary>
        /// 產生方法顯示簽名，供 UI 顯示與刪除比對共用，避免格式不一致。
        /// </summary>
        private static string GetMethodSignature(IMethodSymbol symbol)
        {
            return symbol.ToDisplayString(MethodSignatureDisplayFormat);
        }

        /// <summary>
        /// 遍歷解決方案中所有專案的文件，列舉所有方法宣告及其對應的語意符號。
        /// 快取每個專案的 Compilation，每個專案只呼叫一次 GetCompilationAsync。
        /// </summary>
        private static async Task<List<(Project project, Document document, MethodDeclarationSyntax method, IMethodSymbol symbol)>>
            EnumerateMethodsAsync(Solution solution)
        {
            var result = new List<(Project project, Document document, MethodDeclarationSyntax method, IMethodSymbol symbol)>();

            foreach (var project in solution.Projects)
            {
                var compilation = await project.GetCompilationAsync();
                if (compilation == null) continue;

                foreach (var document in project.Documents)
                {
                    var syntaxTree = await document.GetSyntaxTreeAsync();
                    if (syntaxTree == null) continue;

                    var root = await syntaxTree.GetRootAsync();
                    var methodNodes = root.DescendantNodes().OfType<MethodDeclarationSyntax>();

                    foreach (var methodNode in methodNodes)
                    {
                        var model = compilation.GetSemanticModel(methodNode.SyntaxTree);
                        var symbol = model.GetDeclaredSymbol(methodNode) as IMethodSymbol;
                        if (symbol == null) continue;

                        result.Add((project, document, methodNode, symbol));
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// 分析指定的解決方案檔案，找出所有未被引用的 public / private / protected 方法。
        /// </summary>
        /// <param name="solutionPath">.sln/.slnx/.csproj 檔案的完整路徑。</param>
        /// <param name="warnings">若提供，會加入 MSBuild 載入時的警告訊息。</param>
        /// <returns>回傳包含所有未參照方法及其來源位置的清單。</returns>
        /// <exception cref="ArgumentException">當路徑為空、格式不正確或檔案不存在時拋出。</exception>
        public static async Task<List<MethodResult>> Check(string solutionPath, ICollection<string>? warnings = null)
        {
            // 存放未參照方法的清單
            List<MethodResult> list = new List<MethodResult>();

            // ===== 參數驗證 =====
            if (string.IsNullOrEmpty(solutionPath))
            {
                throw new ArgumentException("Solution path cannot be null or empty.");
            }
            string ext = Path.GetExtension(solutionPath).ToLower();
            if (ext != ".sln" && ext != ".slnx" && ext != ".csproj")
            {
                throw new ArgumentException("Path must have a .sln / .slnx / .csproj extension.");
            }
            if (!File.Exists(solutionPath))
            {
                throw new ArgumentException("Solution/project file does not exist.");
            }

            // ===== 建立工作區並開啟解決方案或專案 =====
            using var workspace = CreateWorkspace(out var loadFailures, out var loadWarnings);
            var solution = await OpenSolutionOrProjectAsync(workspace, solutionPath, loadFailures, loadWarnings);
            if (loadFailures.Count > 0)
                throw new InvalidOperationException(FormatLoadFailureMessage(loadFailures));

            // ===== 遍歷所有方法並檢查引用情形 =====
            foreach (var (project, document, method, symbol) in await EnumerateMethodsAsync(solution))
            {
                // 只檢查目標存取層級的方法（public / private / protected）
                if (!ShouldAnalyzeAccessibility(symbol.DeclaredAccessibility))
                    continue;

                // 跳過 Controller 類別中的方法（通常是 MVC/Web API 的控制器方法）
                if (symbol.ContainingType.Name.Contains("Controller"))
                    continue;
                // 跳過 Test 相關類別中的方法（測試方法的引用不計入）
                if (symbol.ContainingType.Name.Contains("Test"))
                    continue;
                // 跳過 Main 方法（程式入口點，不應視為孤兒方法）
                if (symbol.Name == "Main")
                    continue;

                // 使用 SymbolFinder 在整個解決方案中查詢此方法的所有引用位置
                var references = await SymbolFinder.FindReferencesAsync(symbol, solution);
                var referenceCount = references.Sum(r => r.Locations.Count());

                // 引用次數為 0，表示此方法是孤兒方法
                if (referenceCount == 0)
                {
                    list.Add(CreateMethodResult(project, document, method, symbol));
                }
            }

            if (loadFailures.Count > 0)
                throw new InvalidOperationException(FormatLoadFailureMessage(loadFailures));
            foreach (var warning in loadWarnings)
                warnings?.Add(warning);

            // 多目標框架專案的每個框架都會列出同一宣告，只保留一筆
            return list.Distinct().ToList();
        }

        /// <summary>
        /// 建立指向指定宣告的結果模型。
        /// </summary>
        private static MethodResult CreateMethodResult(
            Project project, Document document, MethodDeclarationSyntax method, IMethodSymbol symbol) =>
            new MethodResult(
                GetMethodSignature(symbol),
                project.FilePath ?? string.Empty,
                document.FilePath ?? string.Empty,
                method.SpanStart)
            {
                Line = method.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1
            };

        /// <summary>
        /// 列出刪除指定方法時會連帶刪除的其他方法，不修改任何檔案。
        /// </summary>
        /// <param name="solutionPath">.sln/.slnx/.csproj 檔案的完整路徑。</param>
        /// <param name="methods">使用者選取的方法。</param>
        /// <returns>未選取但會一併刪除的方法（介面宣告、其他實作、override、partial 的另一半）。</returns>
        /// <exception cref="InvalidOperationException">專案載入不完整時拋出。</exception>
        public static async Task<List<MethodResult>> GetCascadedMethodsAsync(
            string solutionPath, IReadOnlyCollection<MethodResult> methods)
        {
            using var workspace = CreateWorkspace(out var loadFailures, out var loadWarnings);
            var solution = await OpenSolutionOrProjectAsync(workspace, solutionPath, loadFailures, loadWarnings);
            if (loadFailures.Count > 0)
                throw new InvalidOperationException(FormatLoadFailureMessage(loadFailures));

            return (await PlanRemovalAsync(solution, methods)).cascaded;
        }

        /// <summary>
        /// 計算完整的刪除範圍：找到的選取方法、連帶刪除的方法，以及對應的語法節點。
        /// </summary>
        private static async Task<(
            Dictionary<Microsoft.CodeAnalysis.DocumentId, HashSet<MethodDeclarationSyntax>> nodesToRemove,
            HashSet<MethodResult> found,
            List<MethodResult> cascaded)> PlanRemovalAsync(
            Solution solution, IReadOnlyCollection<MethodResult> methods)
        {
            var nodesToRemove = new Dictionary<Microsoft.CodeAnalysis.DocumentId, HashSet<MethodDeclarationSyntax>>();
            var found = new HashSet<MethodResult>();
            var allMethods = await EnumerateMethodsAsync(solution);

            foreach (var target in methods.Distinct())
            {
                if (!allMethods.Any(m => IsSameDeclaration(target, m.project, m.document, m.method, m.symbol)))
                    continue;

                // 多目標框架或連結檔案中，同一宣告會出現在多個 Document；刪除會影響全部，必須一起檢查
                var declarations = allMethods.Where(m =>
                    m.method.SpanStart == target.SpanStart
                    && string.Equals(m.document.FilePath, target.DocumentPath, StringComparison.Ordinal)).ToList();

                // 檔案在掃描後可能已變動；已有引用時視為過期，不刪除
                var unreferenced = true;
                foreach (var declaration in declarations)
                    unreferenced = unreferenced && await IsStillUnreferencedAsync(solution, declaration.symbol);
                if (!unreferenced)
                    continue;

                found.Add(target);
                foreach (var (_, document, method, symbol) in declarations)
                {
                    AddNodeToRemove(document.Id, method, nodesToRemove);
                    await MarkRelatedMethodsForRemoval(solution, symbol, nodesToRemove);
                }
            }

            var selected = found.Select(m => (m.DocumentPath, m.SpanStart)).ToHashSet();
            var cascaded = allMethods
                .Where(m => nodesToRemove.TryGetValue(m.document.Id, out var nodes) && nodes.Contains(m.method))
                .Select(m => CreateMethodResult(m.project, m.document, m.method, m.symbol))
                .DistinctBy(m => (m.DocumentPath, m.SpanStart))
                .Where(m => !selected.Contains((m.DocumentPath, m.SpanStart)))
                .ToList();

            return (nodesToRemove, found, cascaded);
        }

        /// <summary>
        /// 取得刪除方法時要移除的文字範圍，包含方法前的註解與空白，但保留前置處理指令。
        /// </summary>
        private static TextSpan GetRemovalSpan(MethodDeclarationSyntax method)
        {
            var directives = method.GetLeadingTrivia().Where(trivia => trivia.IsDirective).ToList();
            var start = directives.Count > 0 ? directives[^1].FullSpan.End : method.FullSpan.Start;
            return TextSpan.FromBounds(start, method.FullSpan.End);
        }

        /// <summary>
        /// 批次刪除多個方法。只開啟一次工作區，在單一交易中完成所有刪除。
        /// 若方法有實作介面（explicit 或 implicit），也會一併刪除介面中的方法宣告。
        /// 呼叫端應檢查 <see cref="RemoveResult"/> 以判斷是否為完全成功、部分成功或失敗，
        /// 並一併顯示 <paramref name="message"/> 以提供完整資訊。
        /// </summary>
        /// <param name="solutionPath">.sln/.slnx/.csproj 檔案的完整路徑。</param>
        /// <param name="methods">要刪除的方法結果清單。</param>
        /// <returns>回傳 tuple，包含刪除結果狀態及描述訊息。</returns>
        public static async Task<(RemoveResult result, string message)> RemoveMethodsAsync(
            string solutionPath, IReadOnlyCollection<MethodResult> methods)
        {
            // ===== 建立工作區並開啟解決方案或專案 =====
            using var workspace = CreateWorkspace(out var loadFailures, out var loadWarnings);
            var solution = await OpenSolutionOrProjectAsync(workspace, solutionPath, loadFailures, loadWarnings);
            if (loadFailures.Count > 0)
                return (RemoveResult.Failed, FormatLoadFailureMessage(loadFailures));

            var (nodesToRemove, foundMethods, cascaded) = await PlanRemovalAsync(solution, methods);

            // ===== 檢查是否有未找到的簽名 =====
            var notFound = methods.Where(method => !foundMethods.Contains(method)).ToList();
            if (nodesToRemove.Count == 0)
            {
                return (RemoveResult.Failed, $"找不到任何指定的方法，或檔案已變動、方法已有引用，請重新掃描。");
            }

            // ===== 執行刪除操作 =====
            // 同一實體檔案可能對應多個 Document，因此依檔案合併刪除範圍，
            // 並將相同內容套用到所有對應的 Document。以文字更新，驗證時才會重新剖析。
            var updatedSolution = solution;

            foreach (var file in nodesToRemove.GroupBy(kvp => solution.GetDocument(kvp.Key)!.FilePath))
            {
                var changes = file.SelectMany(kvp => kvp.Value)
                    .Select(GetRemovalSpan)
                    .Distinct()
                    .OrderBy(span => span.Start)
                    .Select(span => new TextChange(span, string.Empty));
                var text = await solution.GetDocument(file.First().Key)!.GetTextAsync();
                var updatedText = text.WithChanges(changes);

                foreach (var documentId in solution.GetDocumentIdsWithFilePath(file.Key))
                {
                    if (solution.GetDocument(documentId) != null)
                        updatedSolution = updatedSolution.WithDocumentText(documentId, updatedText);
                }
            }

            // 在記憶體中驗證，通過後才寫入檔案。
            var originalErrors = await GetCompilationErrorsAsync(solution);
            if (originalErrors.Count > 0)
                return (RemoveResult.Failed, "原始方案有編譯錯誤，已停止刪除：" + string.Join("；", originalErrors.Take(3)));
            var updatedErrors = await GetCompilationErrorsAsync(updatedSolution);
            if (loadFailures.Count > 0)
                return (RemoveResult.Failed, FormatLoadFailureMessage(loadFailures));
            if (updatedErrors.Count > 0)
                return (RemoveResult.Failed, "刪除後會產生編譯錯誤，未寫入任何變更：" + string.Join("；", updatedErrors.Take(3)));

            // ===== 套用變更 =====
            bool applied = workspace.TryApplyChanges(updatedSolution);
            if (applied)
            {
                var cascadedMessage = cascaded.Count == 0
                    ? string.Empty
                    : $"\n另連帶刪除 {cascaded.Count} 個方法：\n{string.Join("\n", cascaded.Select(m => m.DisplayName))}";
                if (notFound.Count > 0)
                {
                    return (RemoveResult.Partial,
                        $"已成功刪除 {foundMethods.Count} 個方法（共 {methods.Count} 個，{notFound.Count} 個方法未找到匹配宣告）。{cascadedMessage}");
                }
                return (RemoveResult.Success, $"已成功刪除 {foundMethods.Count} 個方法。{cascadedMessage}");
            }
            else
            {
                return (RemoveResult.Failed, "套用變更失敗。");
            }
        }

        /// <summary>
        /// 刪除指定的單一方法。重新開啟解決方案，找到符合簽名的方法並刪除。
        /// 若該方法有實作介面（explicit 或 implicit），也會一併刪除介面中的方法宣告。
        /// </summary>
        /// <param name="solutionPath">.sln/.slnx/.csproj 檔案的完整路徑。</param>
        /// <param name="method">要刪除的方法結果。</param>
        /// <returns>回傳 tuple，包含刪除結果狀態及描述訊息。</returns>
        public static async Task<(RemoveResult result, string message)> RemoveMethodAsync(
            string solutionPath, MethodResult method)
        {
            return await RemoveMethodsAsync(solutionPath, new[] { method });
        }

        private static async Task<List<string>> GetCompilationErrorsAsync(Solution solution)
        {
            var errors = new List<string>();
            foreach (var project in solution.Projects)
            {
                var compilation = await project.GetCompilationAsync();
                if (compilation == null)
                {
                    errors.Add($"{project.Name} 無法取得 Compilation");
                    continue;
                }
                errors.AddRange(compilation.GetDiagnostics()
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(d => $"{project.Name}: {d}"));
            }
            return errors;
        }

        /// <summary>
        /// 找到指定符號（介面成員或 partial 方法的另一半）的原始碼宣告，並標記為待刪除。
        /// </summary>
        /// <param name="solution">Roslyn 解決方案物件。</param>
        /// <param name="target">要標記的方法符號。</param>
        /// <param name="nodesToRemove">待刪除節點的字典。</param>
        /// <returns>找到宣告時回傳 true；宣告不在原始碼中（例如來自 NuGet 套件）時回傳 false。</returns>
        private static async Task<bool> FindAndMarkDeclarationForRemoval(
            Solution solution,
            IMethodSymbol target,
            Dictionary<Microsoft.CodeAnalysis.DocumentId, HashSet<MethodDeclarationSyntax>> nodesToRemove)
        {
            foreach (var (_, document, method, symbol) in await EnumerateMethodsAsync(solution))
            {
                if (SymbolEqualityComparer.Default.Equals(symbol, target))
                {
                    AddNodeToRemove(document.Id, method, nodesToRemove);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 找到隱含實作的介面方法並標記為待刪除。
        /// 隱含實作是指類別中以 public void MyMethod() 或 public override void MyMethod()
        /// 實作 IMyInterface.MyMethod() 的情況。
        /// </summary>
        /// <param name="solution">Roslyn 解決方案物件。</param>
        /// <param name="methodSymbol">類別中要刪除的方法符號。</param>
        /// <param name="nodesToRemove">待刪除節點的字典。</param>
        private static async Task FindAndMarkImplicitInterfaceMethodsForRemoval(
            Solution solution,
            IMethodSymbol methodSymbol,
            Dictionary<Microsoft.CodeAnalysis.DocumentId, HashSet<MethodDeclarationSyntax>> nodesToRemove)
        {
            // 取得包含此方法的類別所實作的所有介面
            var containingType = methodSymbol.ContainingType;
            if (containingType == null) return;

            // 遍歷此類別的所有介面（包含繼承鏈上的介面）
            foreach (var iface in containingType.AllInterfaces)
            {
                foreach (var member in iface.GetMembers(methodSymbol.Name).OfType<IMethodSymbol>())
                {
                    var implementation = containingType.FindImplementationForInterfaceMember(member);
                    if (SymbolEqualityComparer.Default.Equals(implementation, methodSymbol))
                    {
                        // 介面宣告未刪除時，其他類別的實作必須保留
                        if (await FindAndMarkDeclarationForRemoval(solution, member, nodesToRemove))
                            await FindAllImplementingMethodsForRemoval(solution, member, nodesToRemove);
                    }
                }
            }
        }

        /// <summary>
        /// 找到所有實作指定介面方法的類別方法，並標記為待刪除。
        /// 當介面方法被刪除時，所有 override 或隱含實作該介面的類別方法也會被刪除。
        /// </summary>
        /// <param name="solution">Roslyn 解決方案物件。</param>
        /// <param name="ifaceMethod">介面中的方法符號。</param>
        /// <param name="nodesToRemove">待刪除節點的字典。</param>
        private static async Task FindAllImplementingMethodsForRemoval(
            Solution solution,
            IMethodSymbol ifaceMethod,
            Dictionary<Microsoft.CodeAnalysis.DocumentId, HashSet<MethodDeclarationSyntax>> nodesToRemove)
        {
            foreach (var (_, document, method, symbol) in await EnumerateMethodsAsync(solution))
            {
                // 檢查是否是 explicit implementation
                foreach (var explicitImpl in symbol.ExplicitInterfaceImplementations)
                {
                    if (SymbolEqualityComparer.Default.Equals(explicitImpl, ifaceMethod))
                    {
                        AddNodeToRemove(document.Id, method, nodesToRemove);
                        break;
                    }
                }

                var methodContainingType = symbol.ContainingType;
                var implementation = methodContainingType?.FindImplementationForInterfaceMember(ifaceMethod);
                if (SymbolEqualityComparer.Default.Equals(implementation, symbol))
                {
                    AddNodeToRemove(document.Id, method, nodesToRemove);
                }
            }
        }

        /// <summary>
        /// 判斷結果模型是否指向指定的唯一方法宣告。
        /// 除了位置，也比對簽名，避免掃描後檔案變動使同一位置落在不同方法上。
        /// </summary>
        private static bool IsSameDeclaration(
            MethodResult target,
            Project project,
            Document document,
            MethodDeclarationSyntax method,
            IMethodSymbol symbol)
        {
            return string.Equals(target.ProjectPath, project.FilePath, StringComparison.Ordinal)
                && string.Equals(target.DocumentPath, document.FilePath, StringComparison.Ordinal)
                && target.SpanStart == method.SpanStart
                && string.Equals(target.Signature, GetMethodSignature(symbol), StringComparison.Ordinal);
        }

        /// <summary>
        /// 刪除前重新確認方法仍沒有任何引用。
        /// </summary>
        private static async Task<bool> IsStillUnreferencedAsync(Solution solution, IMethodSymbol symbol)
        {
            var references = await SymbolFinder.FindReferencesAsync(symbol, solution);
            return !references.Any(r => r.Locations.Any());
        }

        /// <summary>
        /// 標記指定方法相關的介面宣告與 override 方法。
        /// </summary>
        private static async Task MarkRelatedMethodsForRemoval(
            Solution solution,
            IMethodSymbol symbol,
            Dictionary<Microsoft.CodeAnalysis.DocumentId, HashSet<MethodDeclarationSyntax>> nodesToRemove)
        {
            var allMethods = await EnumerateMethodsAsync(solution);
            var processed = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            await MarkDirectRelatedMethodsForRemoval(solution, symbol, nodesToRemove);
            processed.Add(symbol);
            while (true)
            {
                var pending = allMethods.Where(m =>
                    nodesToRemove.TryGetValue(m.document.Id, out var nodes) && nodes.Contains(m.method)
                    && !processed.Contains(m.symbol)).ToList();
                if (pending.Count == 0) break;
                foreach (var item in pending)
                {
                    if (processed.Add(item.symbol))
                        await MarkDirectRelatedMethodsForRemoval(solution, item.symbol, nodesToRemove);
                }
            }
        }

        private static async Task MarkDirectRelatedMethodsForRemoval(
            Solution solution,
            IMethodSymbol symbol,
            Dictionary<Microsoft.CodeAnalysis.DocumentId, HashSet<MethodDeclarationSyntax>> nodesToRemove)
        {
            // 直接刪除介面宣告時，連同所有實作（含 explicit）一併刪除，避免留下無法編譯的成員
            if (symbol.ContainingType?.TypeKind == TypeKind.Interface)
            {
                await FindAllImplementingMethodsForRemoval(solution, symbol, nodesToRemove);
            }

            foreach (var ifaceMethod in symbol.ExplicitInterfaceImplementations)
            {
                if (await FindAndMarkDeclarationForRemoval(solution, ifaceMethod, nodesToRemove))
                    await FindAllImplementingMethodsForRemoval(solution, ifaceMethod, nodesToRemove);
            }

            // partial 方法的定義與實作必須一起刪除
            var otherPart = symbol.PartialDefinitionPart ?? symbol.PartialImplementationPart;
            if (otherPart != null)
                await FindAndMarkDeclarationForRemoval(solution, otherPart, nodesToRemove);

            await FindAndMarkImplicitInterfaceMethodsForRemoval(
                solution, symbol, nodesToRemove);

            if (symbol.IsVirtual || symbol.IsAbstract || symbol.IsOverride)
            {
                await FindAndMarkOverridingMethodsForRemoval(
                    solution, symbol, nodesToRemove);
            }
        }

        /// <summary>
        /// 將方法節點安全地加入待刪除字典。
        /// </summary>
        private static void AddNodeToRemove(
            Microsoft.CodeAnalysis.DocumentId documentId,
            MethodDeclarationSyntax method,
            Dictionary<Microsoft.CodeAnalysis.DocumentId, HashSet<MethodDeclarationSyntax>> nodesToRemove)
        {
            if (!nodesToRemove.TryGetValue(documentId, out var set))
            {
                set = new HashSet<MethodDeclarationSyntax>();
                nodesToRemove[documentId] = set;
            }
            set.Add(method);
        }

        /// <summary>
        /// 找到所有 override 指定方法（透過繼承鏈）的方法，並標記為待刪除。
        /// 當刪除 abstract class 的方法時，所有 override 它的 derived class 方法都應該被刪除。
        /// </summary>
        /// <param name="solution">Roslyn 解決方案物件。</param>
        /// <param name="methodToOverride">被 override 的方法（可能是 abstract 或 virtual）。</param>
        /// <param name="nodesToRemove">待刪除節點的字典。</param>
        private static async Task FindAndMarkOverridingMethodsForRemoval(
            Solution solution,
            IMethodSymbol methodToOverride,
            Dictionary<Microsoft.CodeAnalysis.DocumentId, HashSet<MethodDeclarationSyntax>> nodesToRemove)
        {
            foreach (var (_, document, method, symbol) in await EnumerateMethodsAsync(solution))
            {
                // 檢查此方法的 override 鏈是否包含目標方法
                var overridden = symbol.OverriddenMethod;
                while (overridden != null)
                {
                    if (SymbolEqualityComparer.Default.Equals(overridden, methodToOverride))
                    {
                        AddNodeToRemove(document.Id, method, nodesToRemove);
                        break;
                    }
                    overridden = overridden.OverriddenMethod;
                }
            }
        }

        /// <summary>
        /// 比對 Roslyn 轉送的 MSBuild 建置訊息，格式取自 Roslyn 的在地化資源。
        /// 取不到資源時為 null，所有診斷都視為載入失敗。
        /// </summary>
        private static readonly Regex? MSBuildMessagePattern = CreateMSBuildMessagePattern();

        private static Regex? CreateMSBuildMessagePattern()
        {
            try
            {
                var format = new ResourceManager(
                    "Microsoft.CodeAnalysis.MSBuild.WorkspaceMSBuildResources", typeof(MSBuildWorkspace).Assembly)
                    .GetString("Msbuild_failed_when_processing_the_file_0_with_message_1");
                return format == null ? null : new Regex(
                    "^" + Regex.Escape(format).Replace(@"\{0}", ".*").Replace(@"\{1}", ".*") + "$",
                    RegexOptions.Singleline);
            }
            catch (MissingManifestResourceException)
            {
                return null;
            }
        }

        /// <summary>
        /// 建立 MSBuildWorkspace 並註冊診斷事件，記錄載入診斷至 Debug 輸出，
        /// 將載入失敗收集到 <paramref name="failures"/>，警告收集到 <paramref name="warnings"/>。
        /// </summary>
        private static MSBuildWorkspace CreateWorkspace(
            out List<string> failures, out List<string> warnings)
        {
            var collected = new List<string>();
            failures = collected;
            var collectedWarnings = new List<string>();
            warnings = collectedWarnings;
            var workspace = MSBuildWorkspace.Create();
            workspace.RegisterWorkspaceFailedHandler(e =>
            {
                System.Diagnostics.Debug.WriteLine($"[ZeroReferences] MSBuild 診斷: {e.Diagnostic}");
                // Roslyn 將一般 MSBuild 警告也標為 Failure，無法用 Kind 區分，因此依訊息格式判斷。
                // 真正中斷載入的情況由 OpenSolutionOrProjectAsync 檢查專案內容。
                if (e.Diagnostic.Kind == WorkspaceDiagnosticKind.Warning
                    || MSBuildMessagePattern?.IsMatch(e.Diagnostic.Message) == true)
                    collectedWarnings.Add(e.Diagnostic.Message);
                else
                    collected.Add(e.Diagnostic.Message);
            });
            return workspace;
        }

        /// <summary>
        /// 組合載入失敗時拒絕刪除的訊息。專案載入不完整時，引用分析可能漏掉引用端，刪除並不安全。
        /// </summary>
        private static string FormatLoadFailureMessage(IReadOnlyList<string> failures) =>
            $"專案載入不完整（{failures.Count} 個失敗），已停止作業，請修正載入問題後重新掃描：{string.Join("；", failures.Distinct().Take(3))}";

        /// <summary>
        /// 根據副檔名決定開啟解決方案或專案，回傳 Solution 物件。
        /// .csproj 使用 OpenProjectAsync，.sln/.slnx 使用 OpenSolutionAsync。
        /// 有 MSBuild 訊息且專案沒有任何組件參考時，代表載入中斷，改列為失敗。
        /// </summary>
        private static async Task<Solution> OpenSolutionOrProjectAsync(
            MSBuildWorkspace workspace, string path, List<string> failures, List<string> warnings)
        {
            string ext = Path.GetExtension(path).ToLower();
            var solution = ext == ".csproj"
                ? (await workspace.OpenProjectAsync(path)).Solution
                : await workspace.OpenSolutionAsync(path);

            if (warnings.Count > 0 && solution.Projects.Any(p => p.MetadataReferences.Count == 0))
                failures.AddRange(warnings);
            return solution;
        }
    }
}
