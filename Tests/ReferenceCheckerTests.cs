using System.IO;

namespace ZeroReferences.Tests;

public class ReferenceCheckerTests
{
    // ===== Check() 參數驗證 =====

    [Fact]
    public async Task Check_NullPath_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => ReferenceChecker.Check(null!));
    }

    [Fact]
    public async Task Check_EmptyPath_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => ReferenceChecker.Check(string.Empty));
    }

    [Fact]
    public async Task Check_InvalidExtension_ThrowsArgumentException()
    {
        var path = Path.Combine(Path.GetTempPath(), "test.txt");
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ReferenceChecker.Check(path));
        Assert.Contains(".csproj", ex.Message);
    }

    [Theory]
    [InlineData(".sln")]
    [InlineData(".slnx")]
    [InlineData(".csproj")]
    public async Task Check_NonExistentFile_ThrowsArgumentException(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nonexistent_{Guid.NewGuid():N}{extension}");
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ReferenceChecker.Check(path));
        Assert.Contains("exist", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(".sln")]
    [InlineData(".slnx")]
    [InlineData(".csproj")]
    public async Task Check_ValidExtensionButNonExistent_DoesNotRejectExtension(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nonexistent_{Guid.NewGuid():N}{extension}");
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ReferenceChecker.Check(path));
        Assert.DoesNotContain("extension", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ===== RemoveMethodsAsync() 參數驗證 =====

    [Fact]
    public async Task RemoveMethodsAsync_NullSignatures_Throws()
    {
        var path = Path.Combine(Path.GetTempPath(), $"test_{Guid.NewGuid():N}.sln");
        await Assert.ThrowsAnyAsync<Exception>(
            () => ReferenceChecker.RemoveMethodsAsync(path, null!));
    }

    [Fact]
    public async Task RemoveMethodAsync_NonExistentFile_ReturnsExpectedError()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nonexistent_{Guid.NewGuid():N}.sln");
        try
        {
            await ReferenceChecker.RemoveMethodAsync(path, new MethodResult("some signature", "", "", -1));
        }
        catch (Exception ex)
        {
            Assert.IsNotType<NullReferenceException>(ex);
        }
    }

    // ===== Check() 整合測試 =====

    /// <summary>
    /// 驗證孤兒方法會被正確偵測。
    /// 建立兩個方法：UsedMethod（被 Main 呼叫）與 OrphanMethod（無引用）。
    /// Check() 應該只回傳 OrphanMethod。
    /// </summary>
    [Fact]
    public async Task Check_OrphanMethod_DetectsUnreferencedMethod()
    {
        var code = @"
namespace TestNs {
    public class MyClass {
        public void UsedMethod() { }
        public void OrphanMethod() { }
        public static void Main() { new MyClass().UsedMethod(); }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("MyClass.cs", code));
        try
        {
            var result = await ReferenceChecker.Check(slnPath);
            Assert.Contains(result, r => r.Signature.Contains("OrphanMethod"));
            Assert.DoesNotContain(result, r => r.Signature.Contains("UsedMethod"));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證有引用的方法不會被標記為孤兒方法。
    /// MethodA 被 MethodB 呼叫，MethodB 被 Main 呼叫，兩者都不應是孤兒方法。
    /// </summary>
    [Fact]
    public async Task Check_ReferencedMethod_NotMarkedAsOrphan()
    {
        var code = @"
namespace TestNs {
    public class MyClass {
        public void MethodA() { }
        public void MethodB() { MethodA(); }
        public static void Main() { new MyClass().MethodB(); }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("MyClass.cs", code));
        try
        {
            var result = await ReferenceChecker.Check(slnPath);
            Assert.DoesNotContain(result, r => r.Signature.Contains("MethodA"));
            Assert.DoesNotContain(result, r => r.Signature.Contains("MethodB"));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證 Controller 類別中的方法會被排除。
    /// </summary>
    [Fact]
    public async Task Check_ControllerClass_Excluded()
    {
        var code = @"
namespace TestNs {
    public class MyController {
        public void Foo() { }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("MyController.cs", code));
        try
        {
            var result = await ReferenceChecker.Check(slnPath);
            Assert.DoesNotContain(result, r => r.Signature.Contains("MyController"));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證 Test 類別中的方法會被排除。
    /// </summary>
    [Fact]
    public async Task Check_TestClass_Excluded()
    {
        var code = @"
namespace TestNs {
    public class MyTest {
        public void TestFoo() { }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("MyTest.cs", code));
        try
        {
            var result = await ReferenceChecker.Check(slnPath);
            Assert.DoesNotContain(result, r => r.Signature.Contains("MyTest"));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證刪除單一方法後，該方法不再出現於 Check() 回傳結果中。
    /// </summary>
    [Fact]
    public async Task RemoveMethodAsync_SingleMethod_RemovesFromProject()
    {
        var code = @"
namespace TestNs {
    public class MyClass {
        public void OrphanMethod() { }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("MyClass.cs", code));
        try
        {
            // 第一次檢查：確認孤兒方法存在
            var before = await ReferenceChecker.Check(slnPath);
            Assert.Contains(before, r => r.Signature.Contains("OrphanMethod"));

            // 刪除該方法
            var method = before.First(r => r.Signature.Contains("OrphanMethod"));
            var (result, _) = await ReferenceChecker.RemoveMethodAsync(slnPath, method);
            Assert.Equal(RemoveResult.Success, result);

            // 第二次檢查：確認方法已不存在
            var after = await ReferenceChecker.Check(slnPath);
            Assert.DoesNotContain(after, r => r.Signature.Contains("OrphanMethod"));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證刪除具有介面實作的方法時，介面中的方法也會被連帶刪除。
    /// </summary>
    [Fact]
    public async Task RemoveMethodAsync_WithInterfaceImplementation_RemovesInterfaceMethod()
    {
        var code = @"
namespace TestNs {
    public interface IMyInterface {
        void DoSomething();
    }
    public class MyClass : IMyInterface {
        public void DoSomething() { }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            // 確認孤兒方法存在（實作與介面方法都是孤兒）
            var before = await ReferenceChecker.Check(slnPath);
            Assert.Contains(before, r => r.Signature.Contains("DoSomething"));

            // 刪除實作類別中的方法
            var method = before.First(r => r.Signature.Contains("MyClass") && r.Signature.Contains("DoSomething"));
            var (result, message) = await ReferenceChecker.RemoveMethodAsync(slnPath, method);
            Assert.Equal(RemoveResult.Success, result);

            // 第二次檢查：確認兩個 DoSomething 都已刪除
            var after = await ReferenceChecker.Check(slnPath);
            Assert.DoesNotContain(after, r => r.Signature.Contains("DoSomething"));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證直接刪除介面宣告時，explicit 實作也會一併刪除，不留下無法編譯的成員。
    /// </summary>
    [Fact]
    public async Task RemoveMethodAsync_InterfaceDeclaration_RemovesExplicitImplementation()
    {
        var code = @"
namespace TestNs {
    public interface IWorker {
        void Execute();
    }
    public class Worker : IWorker {
        void IWorker.Execute() { }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var before = await ReferenceChecker.Check(slnPath);
            var method = before.First(r => r.Signature.Contains("IWorker.Execute"));

            var (result, _) = await ReferenceChecker.RemoveMethodAsync(slnPath, method);
            Assert.Equal(RemoveResult.Success, result);

            var text = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(slnPath)!, "Code.cs"));
            Assert.DoesNotContain("Execute", text);
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證掃描後檔案被修改（同一位置變成不同方法）時，拒絕刪除。
    /// </summary>
    [Fact]
    public async Task RemoveMethodAsync_FileChangedAfterScan_RefusesToRemove()
    {
        var code = "namespace TestNs { public class C { public void First() { } public void Second() { } } }";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var before = await ReferenceChecker.Check(slnPath);
            var first = before.First(r => r.Signature.Contains("First"));

            // 掃描後將 First 改名為 Other，使原位置的簽名不同
            var codePath = Path.Combine(Path.GetDirectoryName(slnPath)!, "Code.cs");
            await File.WriteAllTextAsync(codePath, code.Replace("First", "Other"));

            var (result, _) = await ReferenceChecker.RemoveMethodAsync(slnPath, first);
            Assert.Equal(RemoveResult.Failed, result);
            Assert.Contains("Other", await File.ReadAllTextAsync(codePath));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證不同專案中完整簽名相同的方法不會被一起刪除。
    /// </summary>
    [Fact]
    public async Task RemoveMethodAsync_SameSignatureInDifferentProjects_RemovesOnlySelectedDeclaration()
    {
        var code = @"
namespace DuplicateNamespace {
    public class DuplicateType {
        public void Orphan() { }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateMultiProjectSolutionAsync(new[]
        {
            ("ProjectA", "Code.cs", code),
            ("ProjectB", "Code.cs", code)
        });
        try
        {
            var before = await ReferenceChecker.Check(slnPath);
            var duplicateResults = before
                .Where(r => r.Signature.Contains("DuplicateType.Orphan"))
                .ToList();
            Assert.Equal(2, duplicateResults.Count);
            Assert.NotEqual(duplicateResults[0].DisplayName, duplicateResults[1].DisplayName);
            var selected = before.Single(r =>
                r.Signature.Contains("DuplicateType.Orphan") &&
                r.ProjectPath.EndsWith("ProjectA.csproj", StringComparison.OrdinalIgnoreCase));

            var (result, _) = await ReferenceChecker.RemoveMethodAsync(slnPath, selected);

            Assert.Equal(RemoveResult.Success, result);
            var projectA = Path.Combine(Path.GetDirectoryName(slnPath)!, "ProjectA", "Code.cs");
            var projectB = Path.Combine(Path.GetDirectoryName(slnPath)!, "ProjectB", "Code.cs");
            Assert.DoesNotContain("Orphan", await File.ReadAllTextAsync(projectA));
            Assert.Contains("Orphan", await File.ReadAllTextAsync(projectB));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證刪除 base class 的 virtual/abstract 方法時，
    /// derived class 中 override 該方法也會被連帶刪除。
    /// </summary>
    [Fact]
    public async Task RemoveMethodAsync_WithOverride_RemovesOverridingMethod()
    {
        var code = @"
namespace TestNs {
    public abstract class BaseClass {
        public abstract void DoWork();
    }
    public class DerivedClass : BaseClass {
        public override void DoWork() { }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var before = await ReferenceChecker.Check(slnPath);
            Assert.Contains(before, r => r.Signature.Contains("DoWork"));

            // 刪除 base class 的方法（會一併刪除 override）
            var method = before.First(r => r.Signature.Contains("BaseClass") && r.Signature.Contains("DoWork"));
            var (result, _) = await ReferenceChecker.RemoveMethodAsync(slnPath, method);
            Assert.Equal(RemoveResult.Success, result);

            var after = await ReferenceChecker.Check(slnPath);
            Assert.DoesNotContain(after, r => r.Signature.Contains("DoWork"));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證衍生類別中同名但非介面實作的 helper 不會被連帶刪除。
    /// </summary>
    [Fact]
    public async Task RemoveMethodAsync_DerivedPrivateHelperIsNotInterfaceImplementation()
    {
        var code = @"
namespace InterfaceRemoval {
    public interface IWorker {
        void Execute();
    }
    public class BaseWorker : IWorker {
        public virtual void Execute() { }
    }
    public class DerivedWorker : BaseWorker {
        private void Execute() { }
        public void KeepHelperAlive() {
            Execute();
        }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var before = await ReferenceChecker.Check(slnPath);
            var method = before.First(r => r.Signature.Contains("BaseWorker") && r.Signature.Contains("Execute"));

            var (result, _) = await ReferenceChecker.RemoveMethodAsync(slnPath, method);

            Assert.Equal(RemoveResult.Success, result);
            var sourcePath = Path.Combine(Path.GetDirectoryName(slnPath)!, "Code.cs");
            var source = await File.ReadAllTextAsync(sourcePath);
            Assert.Contains("private void Execute", source);
            Assert.Contains("KeepHelperAlive", source);
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證 RemoveMethodsAsync 刪除多個方法時，若有部分簽名找不到，會回傳 Partial。
    /// </summary>
    [Fact]
    public async Task RemoveMethodsAsync_PartialNotFound_ReturnsPartial()
    {
        var code = @"
namespace TestNs {
    public class MyClass {
        public void MethodA() { }
        public void MethodB() { }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("MyClass.cs", code));
        try
        {
            var before = await ReferenceChecker.Check(slnPath);
            var methodA = before.First(r => r.Signature.Contains("MethodA"));

            // 只傳一個存在的簽名 + 一個不存在的簽名
            var (result, message) = await ReferenceChecker.RemoveMethodsAsync(
                slnPath, new List<MethodResult>
                {
                    methodA,
                    new MethodResult("NonExistentSignature_XYZ()", "", "", -1)
                });

            Assert.Equal(RemoveResult.Partial, result);
            Assert.Contains("未找到", message);
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }

    /// <summary>
    /// 驗證 Main 方法不會被視為孤兒方法（應被排除）。
    /// </summary>
    [Fact]
    public async Task Check_MainMethod_Excluded()
    {
        var code = @"
namespace TestNs {
    public class Program {
        public static void Main() { }
    }
}";
        var slnPath = await TestSolutionBuilder.CreateSolutionAsync(("Program.cs", code));
        try
        {
            var result = await ReferenceChecker.Check(slnPath);
            Assert.DoesNotContain(result, r => r.Signature.Contains("Main"));
        }
        finally
        {
            TestSolutionBuilder.Cleanup(slnPath);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoveMethods_CompilationErrors_LeavesFileUnchanged(bool introduceAfterRemoval)
    {
        var code = "public class C { public void Unused() { } public void Broken() { Missing(); } }";
        // 泛型介面的宣告不會連帶刪除，只刪實作會產生 CS0535，編譯驗證必須攔截。
        if (introduceAfterRemoval)
            code = "public interface I<T> { void Unused(); } public class C : I<int> { public void Unused() { } }";
        var path = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var results = await ReferenceChecker.Check(path);
            var target = results.First(r => r.Signature.Contains("C.Unused"));
            var (result, message) = await ReferenceChecker.RemoveMethodsAsync(path, new[] { target });
            Assert.Equal(RemoveResult.Failed, result);
            Assert.Contains("編譯錯誤", message);
            Assert.Equal(code, await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(path)!, "Code.cs")));
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    [Fact]
    public async Task RemoveMethod_ExplicitImplementation_RemovesSiblingsAndOverrides()
    {
        var code = "public interface I { void Run(); } public class A : I { void I.Run() { } } public class B : I { public virtual void Run() { } } public class C : B { public override void Run() { } }";
        var path = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var results = await ReferenceChecker.Check(path);
            var target = results.First(r => r.Signature.Contains("A.") && r.Signature.Contains("Run"));
            var (result, _) = await ReferenceChecker.RemoveMethodAsync(path, target);
            Assert.Equal(RemoveResult.Success, result);
            Assert.DoesNotContain("Run", await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(path)!, "Code.cs")));
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    [Fact]
    public async Task LoadFailure_StopsScanAndRemoval_LeavesFileUnchanged()
    {
        var code = "public class C { public void Unused() { } }";
        var path = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var target = (await ReferenceChecker.Check(path)).First(r => r.Signature.Contains("Unused"));
            var solutionText = await File.ReadAllTextAsync(path);
            var missingProject = "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Missing\", \"Missing.csproj\", \"{A1B2C3D4-E5F6-7890-ABCD-000000000002}\"\nEndProject\n";
            await File.WriteAllTextAsync(path, solutionText.Replace("\nGlobal\n", "\n" + missingProject + "Global\n"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReferenceChecker.Check(path));
            var (result, message) = await ReferenceChecker.RemoveMethodAsync(path, target);
            Assert.Equal(RemoveResult.Failed, result);
            Assert.Contains("載入不完整", message);
            Assert.Equal(code, await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(path)!, "Code.cs")));
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    private static string SourcePath(string path, params string[] parts) =>
        Path.Combine(new[] { Path.GetDirectoryName(path)! }.Concat(parts).ToArray());

    /// <summary>
    /// 驗證同型別的多個 explicit 實作有可區分的顯示名稱，且只刪除選取的介面成員。
    /// </summary>
    [Fact]
    public async Task ExplicitImplementations_AreDistinguishable_AndOnlySelectedIsRemoved()
    {
        var code = "public interface IA { void Run(); }\npublic interface IB { void Run(); }\npublic class C : IA, IB { void IA.Run() { } void IB.Run() { } }";
        var path = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var results = (await ReferenceChecker.Check(path)).Where(r => r.Signature.Contains(" C.")).ToList();
            Assert.Equal(2, results.Select(r => r.DisplayName).Distinct().Count());

            var (result, _) = await ReferenceChecker.RemoveMethodAsync(path, results.Single(r => r.Signature.Contains("IB.Run")));
            Assert.Equal(RemoveResult.Success, result);
            var source = await File.ReadAllTextAsync(SourcePath(path, "Code.cs"));
            Assert.Contains("void IA.Run()", source);
            Assert.DoesNotContain("IB.Run", source);
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    /// <summary>
    /// 驗證介面不在原始碼中時，不會連帶刪除其他類別的實作。
    /// </summary>
    [Theory]
    [InlineData("public new void Dispose()")]
    [InlineData("void System.IDisposable.Dispose()")]
    public async Task RemoveMethod_ExternalInterface_KeepsOtherImplementations(string declaration)
    {
        var code = "public class Root : System.IDisposable { public void Dispose() { } }\n" +
            $"public class A : Root, System.IDisposable {{ {declaration} {{ }} }}\n" +
            $"public class B : Root, System.IDisposable {{ {declaration} {{ }} }}";
        var path = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var target = (await ReferenceChecker.Check(path)).Single(r => r.Signature.Contains(" A."));
            var (result, message) = await ReferenceChecker.RemoveMethodAsync(path, target);
            Assert.True(result == RemoveResult.Success, message);
            var lines = await File.ReadAllLinesAsync(SourcePath(path, "Code.cs"));
            Assert.Contains("Dispose()", lines[0]);
            Assert.DoesNotContain("Dispose()", lines[1]);
            Assert.Contains("Dispose()", lines[2]);
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    /// <summary>
    /// 驗證刪除方法時保留前置處理指令，寫出的檔案仍可編譯。
    /// </summary>
    [Theory]
    [InlineData("#region Helpers", "#endregion")]
    [InlineData("#if true", "#endif")]
    public async Task RemoveMethod_KeepsDirectivesBalanced(string open, string close)
    {
        var code = $"public class C {{\n{open}\n    /// <summary>doc</summary>\n    private void Unused() {{ }}\n{close}\n    public void Keep() {{ }}\n}}\n";
        var path = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs", code));
        try
        {
            var target = (await ReferenceChecker.Check(path)).Single(r => r.Signature.Contains("Unused"));
            var (result, message) = await ReferenceChecker.RemoveMethodAsync(path, target);
            Assert.True(result == RemoveResult.Success, message);
            Assert.Equal(
                $"public class C {{\n{open}\n{close}\n    public void Keep() {{ }}\n}}\n",
                await File.ReadAllTextAsync(SourcePath(path, "Code.cs")));
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    /// <summary>
    /// 驗證同一實體檔案屬於多個專案（各有不同編譯符號）時，所有刪除都會保留在檔案中。
    /// </summary>
    [Fact]
    public async Task RemoveMethods_LinkedFile_AppliesAllRemovals()
    {
        var code = "public class C {\n    public void Shared() { }\n#if EXTRA\n    public void Extra() { }\n#endif\n    public void Keep() { }\n}\n";
        var path = await TestSolutionBuilder.CreateMultiProjectSolutionAsync(new[]
        {
            ("ProjectA", "Code.cs", code),
            ("ProjectB", "Other.cs", "public class Other { }")
        });
        try
        {
            var projectB = SourcePath(path, "ProjectB", "ProjectB.csproj");
            await File.WriteAllTextAsync(projectB, (await File.ReadAllTextAsync(projectB)).Replace("</Project>",
                "<PropertyGroup><DefineConstants>$(DefineConstants);EXTRA</DefineConstants></PropertyGroup>" +
                "<ItemGroup><Compile Include=\"../ProjectA/Code.cs\" /></ItemGroup></Project>"));

            var results = await ReferenceChecker.Check(path);
            var targets = new[]
            {
                results.First(r => r.Signature.Contains("Shared") && r.ProjectPath.EndsWith("ProjectA.csproj")),
                results.Single(r => r.Signature.Contains("Extra"))
            };
            var (result, message) = await ReferenceChecker.RemoveMethodsAsync(path, targets);
            Assert.True(result == RemoveResult.Success, message);
            Assert.Equal(
                "public class C {\n#if EXTRA\n#endif\n    public void Keep() { }\n}\n",
                await File.ReadAllTextAsync(SourcePath(path, "ProjectA", "Code.cs")));
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    /// <summary>
    /// 驗證 MSBuild 警告不會中止掃描與刪除。
    /// </summary>
    [Fact]
    public async Task MSBuildWarning_DoesNotStopScanOrRemoval()
    {
        var path = await TestSolutionBuilder.CreateProjectAsync(("Code.cs", "public class C { public void Unused() { } }"));
        try
        {
            await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("</Project>",
                "<Target Name=\"Warn\" BeforeTargets=\"CoreCompile\"><Warning Text=\"sample-warning\" /></Target></Project>"));
            var warnings = new List<string>();
            var target = (await ReferenceChecker.Check(path, warnings)).Single();
            Assert.Contains(warnings, w => w.Contains("sample-warning"));
            var (result, message) = await ReferenceChecker.RemoveMethodAsync(path, target);
            Assert.True(result == RemoveResult.Success, message);
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    /// <summary>
    /// 驗證專案真的無法載入（SDK 不存在）時仍會中止，不會誤判為警告。
    /// </summary>
    [Fact]
    public async Task MSBuildLoadError_StillStopsScan()
    {
        var path = await TestSolutionBuilder.CreateProjectAsync(("Code.cs", "public class C { public void Unused() { } }"));
        try
        {
            await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("Microsoft.NET.Sdk", "No.Such.Sdk"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReferenceChecker.Check(path));
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    /// <summary>
    /// 驗證選取 partial 方法的任一宣告時，定義與實作會一起刪除。
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RemoveMethod_PartialMethod_RemovesBothParts(int index)
    {
        var path = await TestSolutionBuilder.CreateSolutionAsync(
            ("Code.cs", "public partial class C { partial void Unused(); partial void Unused() { } }"));
        try
        {
            var target = (await ReferenceChecker.Check(path))[index];
            var (result, message) = await ReferenceChecker.RemoveMethodAsync(path, target);
            Assert.True(result == RemoveResult.Success, message);
            Assert.DoesNotContain("Unused", await File.ReadAllTextAsync(SourcePath(path, "Code.cs")));
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }

    /// <summary>
    /// 驗證結果訊息會列出連帶刪除的方法。
    /// </summary>
    [Fact]
    public async Task RemoveMethod_ReportsCascadedMethods()
    {
        var path = await TestSolutionBuilder.CreateSolutionAsync(("Code.cs",
            "public interface I { void Run(); } public class A : I { void I.Run() { } } public class B : I { public void Run() { } }"));
        try
        {
            var target = (await ReferenceChecker.Check(path)).Single(r => r.Signature.Contains(" A."));
            var cascaded = await ReferenceChecker.GetCascadedMethodsAsync(path, new[] { target });
            Assert.Equal(2, cascaded.Count);
            Assert.DoesNotContain(target, cascaded);

            var (_, message) = await ReferenceChecker.RemoveMethodAsync(path, target);
            Assert.Contains("連帶刪除 2 個", message);
            Assert.Contains("B.Run()", message);
        }
        finally { TestSolutionBuilder.Cleanup(path); }
    }
}
