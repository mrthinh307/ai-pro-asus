using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

internal static class Program
{
    private static int Main(string[] args)
    {
        string projRoot = args.Length > 0
            ? Path.GetFullPath(args[0])
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        string rawDir = Path.Combine(projRoot, "lib_raw");
        string outDir = Path.Combine(projRoot, "lib_patched");
        string extraSearch1 = args.Length > 1 ? args[1] : rawDir;
        string extraSearch2 = args.Length > 2 ? args[2] : outDir;

        Directory.CreateDirectory(outDir);

        Console.WriteLine("=== [1/2] Patching AsusSSO.dll for Standalone Non-UWP Execution ===");
        PatchAsusSso(
            Path.Combine(rawDir, "AsusSSO.dll"),
            Path.Combine(outDir, "AsusSSO.dll"),
            rawDir, outDir, extraSearch1, extraSearch2);

        Console.WriteLine("=== [2/2] Patching AsusAPI.dll for Standalone Non-UWP Execution ===");
        PatchAsusApi(
            Path.Combine(rawDir, "AsusAPI.dll"),
            Path.Combine(outDir, "AsusAPI.dll"),
            outDir, rawDir, extraSearch1, extraSearch2);

        Console.WriteLine("=== Standalone IL Preprocessing Completed Successfully ===");
        return 0;
    }

    private static void AddResponseObserver(ModuleDefinition module, TypeDefinition runtime)
    {
        if (runtime.Fields.Any(f => f.Name == "ResponseObserver")) return;
        var guard = runtime.Methods.Single(m => m.Name == "GuardHttpResponseBody");
        var action = new TypeReference("System", "Action`2", module, GetMscorlib(module), false);
        action.GenericParameters.Add(new GenericParameter("T1", action));
        action.GenericParameters.Add(new GenericParameter("T2", action));
        var observerType = new GenericInstanceType(action);
        observerType.GenericArguments.Add(guard.Parameters[0].ParameterType);
        observerType.GenericArguments.Add(module.TypeSystem.String);
        var field = new FieldDefinition("ResponseObserver", FieldAttributes.Public | FieldAttributes.Static, observerType);
        runtime.Fields.Add(field);
        var invoke = new MethodReference("Invoke", module.TypeSystem.Void, observerType) { HasThis = true };
        invoke.Parameters.Add(new ParameterDefinition(action.GenericParameters[0]));
        invoke.Parameters.Add(new ParameterDefinition(action.GenericParameters[1]));
        guard.Body.SimplifyMacros();
        var il = guard.Body.GetILProcessor();
        var first = guard.Body.Instructions[0];
        foreach (var instruction in new[] {
            il.Create(OpCodes.Ldsfld, field), il.Create(OpCodes.Brfalse, first),
            il.Create(OpCodes.Ldsfld, field), il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Callvirt, invoke)
        }) il.InsertBefore(first, instruction);
        guard.Body.OptimizeMacros();
        Console.WriteLine("  Added HTTP response observer for status and Retry-After handling");
    }

    private static DefaultAssemblyResolver CreateResolver(params string[] searchDirs)
    {
        var resolver = new DefaultAssemblyResolver();
        foreach (var dir in searchDirs.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            resolver.AddSearchDirectory(dir);
        }
        return resolver;
    }

    private static AssemblyNameReference GetMscorlib(ModuleDefinition module) =>
        module.AssemblyReferences.First(r => r.Name == "mscorlib");

    private static void AssertZeroCoreLibLeak(ModuleDefinition module, string label)
    {
        var leaks = module.AssemblyReferences
            .Where(r => r.Name.Contains("Private.CoreLib", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.FullName)
            .ToList();
        if (leaks.Count > 0)
        {
            throw new InvalidOperationException($"[{label}] System.Private.CoreLib leak detected: {string.Join(", ", leaks)}");
        }
        Console.WriteLine($"  [{label}] CORELIB_LEAKS = 0");
    }

    /// <summary>
    /// Builds IL inside targetMethod that returns Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data")
    /// after ensuring both "data" and "data\log" directories exist.
    /// </summary>
    private static void EmitReturnStandaloneDataDir(ModuleDefinition module, MethodDefinition targetMethod)
    {
        var mscorlib = GetMscorlib(module);
        var strType = module.TypeSystem.String;

        var appDomainType = new TypeReference("System", "AppDomain", module, mscorlib, false);
        var pathType = new TypeReference("System.IO", "Path", module, mscorlib, false);
        var dirType = new TypeReference("System.IO", "Directory", module, mscorlib, false);
        var dirInfoType = new TypeReference("System.IO", "DirectoryInfo", module, mscorlib, false);

        var getCurrentDomain = new MethodReference("get_CurrentDomain", appDomainType, appDomainType) { HasThis = false };
        var getBaseDir = new MethodReference("get_BaseDirectory", strType, appDomainType) { HasThis = true };
        var pathCombine2 = new MethodReference("Combine", strType, pathType) { HasThis = false };
        pathCombine2.Parameters.Add(new ParameterDefinition(strType));
        pathCombine2.Parameters.Add(new ParameterDefinition(strType));

        var createDir = new MethodReference("CreateDirectory", dirInfoType, dirType) { HasThis = false };
        createDir.Parameters.Add(new ParameterDefinition(strType));

        targetMethod.Body = new MethodBody(targetMethod) { InitLocals = true };
        var dataVar = new VariableDefinition(strType);
        targetMethod.Body.Variables.Add(dataVar);

        var il = targetMethod.Body.GetILProcessor();
        // string dataDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");
        il.Emit(OpCodes.Call, getCurrentDomain);
        il.Emit(OpCodes.Callvirt, getBaseDir);
        il.Emit(OpCodes.Ldstr, "data");
        il.Emit(OpCodes.Call, pathCombine2);
        il.Emit(OpCodes.Stloc, dataVar);

        // Directory.CreateDirectory(dataDir);
        il.Emit(OpCodes.Ldloc, dataVar);
        il.Emit(OpCodes.Call, createDir);
        il.Emit(OpCodes.Pop);

        // Directory.CreateDirectory(Path.Combine(dataDir, "log"));
        il.Emit(OpCodes.Ldloc, dataVar);
        il.Emit(OpCodes.Ldstr, "log");
        il.Emit(OpCodes.Call, pathCombine2);
        il.Emit(OpCodes.Call, createDir);
        il.Emit(OpCodes.Pop);

        // return dataDir;
        il.Emit(OpCodes.Ldloc, dataVar);
        il.Emit(OpCodes.Ret);
        targetMethod.Body.MaxStackSize = 4;
    }

    private static void PatchAsusSso(string inputPath, string outputPath, params string[] searchDirs)
    {
        using var resolver = CreateResolver(searchDirs);
        using var asm = AssemblyDefinition.ReadAssembly(inputPath, new ReaderParameters { AssemblyResolver = resolver });
        var module = asm.MainModule;

        var wsHelperCheck = module.GetType("AsusMemberCenterModel.ASUSWebServiceAPI.WebServiceHelper");
        if (wsHelperCheck != null && wsHelperCheck.IsPublic)
        {
            Console.WriteLine("  Input AsusSSO.dll is already standalone-patched (idempotent skip).");
            AssertZeroCoreLibLeak(module, "AsusSSO.dll");
            if (!string.Equals(Path.GetFullPath(inputPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(inputPath, outputPath, overwrite: true);
            }
            return;
        }

        // 1. Redirect FileLogger3.GetLocalDataPath() away from ApplicationData.Current.LocalFolder
        var fl3 = module.GetType("AsusMemberCenterModel.UtilsAPI.FileLogger3")
            ?? throw new InvalidOperationException("AsusSSO FileLogger3 not found.");
        var getLocalPath = fl3.Methods.First(m => m.Name == "GetLocalDataPath");
        EmitReturnStandaloneDataDir(module, getLocalPath);
        Console.WriteLine("  Redirected AsusMemberCenterModel.UtilsAPI.FileLogger3::GetLocalDataPath()");

        // 2. Neutralize legacy async FileLogger.WriteLog if touched outside UWP
        var fl1 = module.GetType("AsusMemberCenterModel.UtilsAPI.FileLogger");
        if (fl1 != null)
        {
            foreach (var m in fl1.Methods.Where(m => m.HasBody && m.ReturnType.FullName == "System.Void" && !m.IsConstructor))
            {
                m.Body = new MethodBody(m);
                m.Body.GetILProcessor().Emit(OpCodes.Ret);
            }
        }

        // 2b. Replace URLGetter.GetURL & StringGetter.GetString bodies completely (removing WinRT ResourceContext locals too!)
        var urlGetter = module.GetType("AsusMemberCenterModel.UtilsAPI.URLGetter")
            ?? throw new InvalidOperationException("AsusSSO URLGetter not found.");
        {
            var mscorlib = GetMscorlib(module);
            var strType = module.TypeSystem.String;
            var intType = module.TypeSystem.Int32;
            var boolType = module.TypeSystem.Boolean;

            var urlsField = urlGetter.Fields.First(f => f.Name == "Urls");
            var kvpOpen = new TypeReference("System.Collections.Generic", "KeyValuePair`2", module, mscorlib, true);
            kvpOpen.GenericParameters.Add(new GenericParameter("TKey", kvpOpen));
            kvpOpen.GenericParameters.Add(new GenericParameter("TValue", kvpOpen));
            var kvpStrStr = new GenericInstanceType(kvpOpen) { GenericArguments = { strType, strType } };

            var listOpen = new TypeReference("System.Collections.Generic", "List`1", module, mscorlib, false);
            listOpen.GenericParameters.Add(new GenericParameter("T", listOpen));
            var listKvp = new GenericInstanceType(listOpen) { GenericArguments = { kvpStrStr } };

            var listGetCount = new MethodReference("get_Count", intType, listKvp) { HasThis = true };
            var listGetItem = new MethodReference("get_Item", listOpen.GenericParameters[0], listKvp) { HasThis = true };
            listGetItem.Parameters.Add(new ParameterDefinition(intType));

            var kvpGetKey = new MethodReference("get_Key", kvpOpen.GenericParameters[0], kvpStrStr) { HasThis = true };
            var kvpGetVal = new MethodReference("get_Value", kvpOpen.GenericParameters[1], kvpStrStr) { HasThis = true };

            var strOpEq = new MethodReference("op_Equality", boolType, strType) { HasThis = false };
            strOpEq.Parameters.Add(new ParameterDefinition(strType));
            strOpEq.Parameters.Add(new ParameterDefinition(strType));

            var getUrl = urlGetter.Methods.First(m => m.Name == "GetURL" && m.Parameters.Count == 1);
            getUrl.Body = new MethodBody(getUrl) { InitLocals = true };
            var idxVar = new VariableDefinition(intType);
            var itemVar = new VariableDefinition(kvpStrStr);
            getUrl.Body.Variables.Add(idxVar);
            getUrl.Body.Variables.Add(itemVar);

            var il = getUrl.Body.GetILProcessor();
            var loopCond = il.Create(OpCodes.Ldloc, idxVar);
            var loopBody = il.Create(OpCodes.Ldsfld, urlsField);
            var nextIter = il.Create(OpCodes.Ldloc, idxVar);

            // int i = 0;
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Stloc, idxVar));
            il.Append(il.Create(OpCodes.Br, loopCond));

            // KeyValuePair<string, string> item = Urls[i];
            il.Append(loopBody);
            il.Append(il.Create(OpCodes.Ldloc, idxVar));
            il.Append(il.Create(OpCodes.Callvirt, listGetItem));
            il.Append(il.Create(OpCodes.Stloc, itemVar));

            // if (item.Key == uid) return item.Value;
            il.Append(il.Create(OpCodes.Ldloca, itemVar));
            il.Append(il.Create(OpCodes.Call, kvpGetKey));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Call, strOpEq));
            il.Append(il.Create(OpCodes.Brfalse, nextIter));

            il.Append(il.Create(OpCodes.Ldloca, itemVar));
            il.Append(il.Create(OpCodes.Call, kvpGetVal));
            il.Append(il.Create(OpCodes.Ret));

            // i++;
            il.Append(nextIter);
            il.Append(il.Create(OpCodes.Ldc_I4_1));
            il.Append(il.Create(OpCodes.Add));
            il.Append(il.Create(OpCodes.Stloc, idxVar));

            // i < Urls.Count
            il.Append(loopCond);
            il.Append(il.Create(OpCodes.Ldsfld, urlsField));
            il.Append(il.Create(OpCodes.Callvirt, listGetCount));
            il.Append(il.Create(OpCodes.Blt, loopBody));

            // return "";
            il.Append(il.Create(OpCodes.Ldstr, ""));
            il.Append(il.Create(OpCodes.Ret));

            getUrl.Body.MaxStackSize = 4;
            getUrl.Body.OptimizeMacros();
            Console.WriteLine("  Rewrote AsusSSO URLGetter::GetURL() with pure managed Urls lookup (zero WinRT ResourceManager)");
        }

        var strGetter = module.GetType("AsusMemberCenterModel.UtilsAPI.StringGetter");
        if (strGetter != null)
        {
            var getStr = strGetter.Methods.FirstOrDefault(m => m.Name == "GetString" && m.Parameters.Count == 1);
            if (getStr != null)
            {
                ReplaceBodyWithStringConst(getStr, "");
                Console.WriteLine("  Bypassed UWP ResourceManager.Current in AsusSSO StringGetter::GetString()");
            }
        }

        // Expose WebServiceRouter for self-test verification
        var wsRouter = module.GetType("AsusMemberCenterModel.ASUSWebServiceAPI.WebServiceRouter");
        if (wsRouter != null) wsRouter.IsPublic = true;

        // 3. Expose internal AOCC OAuth user-data lookup classes so standalone tool can resolve CUSID + Email from aticket cleanly
        string[] typesToExpose =
        [
            "AsusMemberCenterModel.ASUSWebServiceAPI.WebServiceBase",
            "AsusMemberCenterModel.ASUSWebServiceAPI.WebServiceBaseV1",
            "AsusMemberCenterModel.ASUSWebServiceAPI.WebServiceHelper",
            "AsusMemberCenterModel.ASUSWebServiceAPI.AOCC.BaseAOCCOauthApiV1",
            "AsusMemberCenterModel.ASUSWebServiceAPI.AOCC.AOCCOauthGetUserDataV1",
            "AsusMemberCenterModel.ASUSWebServiceAPI.AOCC.AOCCOauthTokenV1",
            "AsusMemberCenterModel.ASUSWebServiceAPI.AOCC.AOCCOauthAccessCodeV1",
            "AsusMemberCenterModel.ASUSWebServiceAPI.AOCC.AOCC_Scope_Index",
            "AsusMemberCenterModel.ASUSWebServiceAPI.AOCC.GetCustomerInfo"
        ];

        foreach (var fullName in typesToExpose)
        {
            var td = module.GetType(fullName);
            if (td != null)
            {
                td.IsPublic = true;
                Console.WriteLine($"  Exposed public type: {fullName}");
            }
        }

        AssertZeroCoreLibLeak(module, "AsusSSO.dll");
        asm.Write(outputPath);
    }

    private static void PatchAsusApi(string inputPath, string outputPath, params string[] searchDirs)
    {
        using var resolver = CreateResolver(searchDirs);
        using var asm = AssemblyDefinition.ReadAssembly(inputPath, new ReaderParameters { AssemblyResolver = resolver });
        var module = asm.MainModule;

        // Upgrade release-bootstrapped libraries as well as fresh vendor libraries.
        if (module.GetType("AsusApi.StandaloneRuntime") is { } existingRuntime)
        {
            AddResponseObserver(module, existingRuntime);
            AssertZeroCoreLibLeak(module, "AsusAPI.dll");
            asm.Write(outputPath);
            return;
        }

        var mscorlib = GetMscorlib(module);

        var objType = module.TypeSystem.Object;
        var strType = module.TypeSystem.String;
        var intType = module.TypeSystem.Int32;
        var longType = module.TypeSystem.Int64;
        var boolType = module.TypeSystem.Boolean;
        var voidType = module.TypeSystem.Void;

        // 1. Inject AsusApi.StandaloneRuntime helper class (in-memory LocalSettings + MemberToken override + HTTP guard)
        var runtimeType = BuildStandaloneRuntimeType(module, mscorlib, out var getDataDirMethod,
            out var setSettingMethod, out var getSettingObjMethod, out var getSettingIntMethod,
            out var getSettingStrMethod, out var hasSettingMethod, out var removeSettingMethod,
            out var cachedTokenField, out var guardHttpMethod);
        module.Types.Add(runtimeType);
        Console.WriteLine("  Injected public static class AsusApi.StandaloneRuntime");

        // 2. Patch Win32Utils.MiscUtils UWP touchpoints
        var miscType = module.GetType("Win32Utils.MiscUtils")
            ?? throw new InvalidOperationException("Win32Utils.MiscUtils not found.");

        ReplaceBodyWithCall0(miscType.Methods.First(m => m.Name == "GetLocalDataPath"), getDataDirMethod);
        ReplaceBodyWithStringConst(miscType.Methods.First(m => m.Name == "GetUwpVersion"), "4.0.82.0");
        ReplaceBodyWithCall1(miscType.Methods.First(m => m.Name == "GetLocalSettingValue"), getSettingObjMethod);
        ReplaceBodyWithCall1(miscType.Methods.First(m => m.Name == "GetLocalSettingStringValue"), getSettingStrMethod);
        ReplaceBodyWithCall1(miscType.Methods.First(m => m.Name == "RemoveLocalSetting"), removeSettingMethod);

        // SetLocalSettingValue(string key, object value) returns previous object
        {
            var setLocal = miscType.Methods.First(m => m.Name == "SetLocalSettingValue");
            setLocal.Body = new MethodBody(setLocal) { InitLocals = true };
            var prevVar = new VariableDefinition(objType);
            setLocal.Body.Variables.Add(prevVar);
            var il = setLocal.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, getSettingObjMethod);
            il.Emit(OpCodes.Stloc, prevVar);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, setSettingMethod);
            il.Emit(OpCodes.Ldloc, prevVar);
            il.Emit(OpCodes.Ret);
            setLocal.Body.MaxStackSize = 3;
        }
        Console.WriteLine("  Redirected Win32Utils.MiscUtils LocalFolder / LocalSettings / UwpVersion");

        // 3. Patch AsusApi.AppSettings (all 7 static methods)
        var appSettings = module.GetType("AsusApi.AppSettings")
            ?? throw new InvalidOperationException("AsusApi.AppSettings not found.");
        foreach (var m in appSettings.Methods.Where(m => m.Name == "SetConfiguration" && m.Parameters.Count == 2))
        {
            m.Body = new MethodBody(m);
            var il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            var pType = m.Parameters[1].ParameterType;
            if (pType.IsValueType)
            {
                il.Emit(OpCodes.Box, pType);
            }
            il.Emit(OpCodes.Call, setSettingMethod);
            il.Emit(OpCodes.Ret);
            m.Body.MaxStackSize = 3;
        }
        ReplaceBodyWithCall1(appSettings.Methods.First(m => m.Name == "GetConfiguration"), getSettingIntMethod);
        ReplaceBodyWithCall1(appSettings.Methods.First(m => m.Name == "GetConfigurationObject"), getSettingObjMethod);
        ReplaceBodyWithCall1(appSettings.Methods.First(m => m.Name == "ExistConfiguration"), hasSettingMethod);
        Console.WriteLine("  Redirected AsusApi.AppSettings to in-memory dictionary");

        // 4. Add RegionCode.StandaloneSetRegion(string regionCode) so we set WW/JP with zero WinRT ApplicationLanguages/LocalSettings calls
        var regionCodeType = module.GetType("AsusApi.Params.CountryParams.RegionCode")
            ?? throw new InvalidOperationException("RegionCode not found.");
        var fldCurrentRegion = regionCodeType.Fields.First(f => f.Name == "_CurrentRegion");
        var fldCurrent = regionCodeType.Fields.First(f => f.Name == "_Current");
        var getRegionFromCode = regionCodeType.Methods.First(m => m.Name == "GetRegionFromCode" && m.Parameters.Count == 1);
        var regionBaseType = module.GetType("AsusApi.Params.CountryParams.Region")
            ?? throw new InvalidOperationException("Region type not found.");
        var getBcp47 = regionBaseType.Methods.First(m => m.Name == "get_Bcp47LangCode");

        var setRegionFast = new MethodDefinition(
            "StandaloneSetRegion",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            voidType);
        setRegionFast.Parameters.Add(new ParameterDefinition("regionCode", ParameterAttributes.None, strType));
        {
            var il = setRegionFast.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, getRegionFromCode);
            il.Emit(OpCodes.Stsfld, fldCurrentRegion);
            il.Emit(OpCodes.Ldsfld, fldCurrentRegion);
            il.Emit(OpCodes.Callvirt, getBcp47);
            il.Emit(OpCodes.Stsfld, fldCurrent);
            il.Emit(OpCodes.Ret);
            setRegionFast.Body.MaxStackSize = 2;
        }
        regionCodeType.Methods.Add(setRegionFast);
        Console.WriteLine("  Added RegionCode::StandaloneSetRegion(string)");

        // 5. Expose LoginData.Ticket & LoginData.CusID + MemberToken + CommonRedeem as public
        var loginDataType = module.GetType("AsusApi.Api.MemberCenter.LoginData")
            ?? throw new InvalidOperationException("LoginData not found.");
        foreach (var m in loginDataType.Methods.Where(m =>
            m.Name is "get_Ticket" or "set_Ticket" or "get_CusID" or "set_CusID"))
        {
            m.IsAssembly = false;
            m.IsPublic = true;
        }

        var memberTokenType = module.GetType("AsusApi.Api.Redeem.MemberToken")
            ?? throw new InvalidOperationException("MemberToken not found.");
        memberTokenType.IsPublic = true;

        var commonRedeemType = module.GetType("AsusApi.Api.Redeem.CommonRedeem")
            ?? throw new InvalidOperationException("CommonRedeem not found.");
        commonRedeemType.IsPublic = true;
        Console.WriteLine("  Exposed LoginData.Ticket/CusID, MemberToken, and CommonRedeem as public (kept original GetSystemId intact)");

        // 6. Short-circuit CommonRedeem.GetMemberToken() when StandaloneRuntime.CachedMemberToken is populated
        {
            var taskTypeGen = new TypeReference("System.Threading.Tasks", "Task`1", module, mscorlib, false);
            taskTypeGen.GenericParameters.Add(new GenericParameter("TResult", taskTypeGen));
            var taskType = new TypeReference("System.Threading.Tasks", "Task", module, mscorlib, false);

            var strIsNullOrWhiteSpace = new MethodReference("IsNullOrWhiteSpace", boolType, strType) { HasThis = false };
            strIsNullOrWhiteSpace.Parameters.Add(new ParameterDefinition(strType));

            var fromResultOpen = new MethodReference("FromResult", new GenericParameter("TResult", new MethodReference("FromResult", voidType, taskType)), taskType)
            {
                HasThis = false
            };
            var gp = new GenericParameter("TResult", fromResultOpen);
            fromResultOpen.GenericParameters.Add(gp);
            fromResultOpen.ReturnType = new GenericInstanceType(taskTypeGen) { GenericArguments = { gp } };
            fromResultOpen.Parameters.Add(new ParameterDefinition(gp));

            var fromResultStr = new GenericInstanceMethod(fromResultOpen);
            fromResultStr.GenericArguments.Add(strType);

            var gmtOuter = commonRedeemType.Methods.First(m => m.Name == "GetMemberToken");
            gmtOuter.Body.SimplifyMacros();
            var il = gmtOuter.Body.GetILProcessor();
            var origFirst = gmtOuter.Body.Instructions[0];

            var ldTok1 = il.Create(OpCodes.Ldsfld, cachedTokenField);
            var callNull = il.Create(OpCodes.Call, strIsNullOrWhiteSpace);
            var brOrig = il.Create(OpCodes.Brtrue, origFirst);
            var ldTok2 = il.Create(OpCodes.Ldsfld, cachedTokenField);
            var callFromRes = il.Create(OpCodes.Call, fromResultStr);
            var retFast = il.Create(OpCodes.Ret);

            il.InsertBefore(origFirst, ldTok1);
            il.InsertBefore(origFirst, callNull);
            il.InsertBefore(origFirst, brOrig);
            il.InsertBefore(origFirst, ldTok2);
            il.InsertBefore(origFirst, callFromRes);
            il.InsertBefore(origFirst, retFast);

            gmtOuter.Body.MaxStackSize = Math.Max(gmtOuter.Body.MaxStackSize, 4);
            gmtOuter.Body.OptimizeMacros();
            Console.WriteLine("  Hooked CommonRedeem::GetMemberToken() fast-path via StandaloneRuntime.CachedMemberToken");
        }

        // 7. Guard non-encrypted HTTP responses (e.g. HTTP 429 {"error":"Rate limit exceeded"}) in MemberToken & CommonRedeem
        HookHttpGuardInStateMachine(memberTokenType, "MemberToken", guardHttpMethod);
        HookHttpGuardInStateMachine(commonRedeemType, "CommonRedeem", guardHttpMethod);

        // 8. Add AsusSsoLoginManager.StandaloneQueryUserDataAsync(string ticket) reusing built-in OAuth client descriptors
        {
            var ssoMgrType = module.GetType("AsusApi.Api.MemberCenter.AsusSsoLoginManager")
                ?? throw new InvalidOperationException("AsusSsoLoginManager not found.");
            var loginSm = ssoMgrType.NestedTypes.First(t => t.Name.StartsWith("<LoginByATicketAsync>d__", StringComparison.Ordinal));
            var loginMove = loginSm.Methods.First(m => m.Name == "MoveNext");
            var ldstrs = loginMove.Body.Instructions
                .Where(i => i.OpCode == OpCodes.Ldstr && i.Operand is string)
                .Select(i => (string)i.Operand)
                .Take(3)
                .ToArray();

            var asusSsoRef = module.AssemblyReferences.First(r => r.Name == "AsusSSO");
            var userDataType = new TypeReference("AsusMemberCenterModel.UserDataModel", "UserData", module, asusSsoRef, false);
            var wsBaseType = new TypeReference("AsusMemberCenterModel.ASUSWebServiceAPI", "WebServiceBase", module, asusSsoRef, false);
            var wsHelperType = new TypeReference("AsusMemberCenterModel.ASUSWebServiceAPI", "WebServiceHelper", module, asusSsoRef, false);
            var aoccGetUserType = new TypeReference("AsusMemberCenterModel.ASUSWebServiceAPI.AOCC", "AOCCOauthGetUserDataV1", module, asusSsoRef, false);

            var aoccCtor = new MethodReference(".ctor", voidType, aoccGetUserType) { HasThis = true };
            aoccCtor.Parameters.Add(new ParameterDefinition(strType));
            aoccCtor.Parameters.Add(new ParameterDefinition(strType));
            aoccCtor.Parameters.Add(new ParameterDefinition(strType));
            aoccCtor.Parameters.Add(new ParameterDefinition(strType));
            aoccCtor.Parameters.Add(new ParameterDefinition(strType));

            var taskTGen = new TypeReference("System.Threading.Tasks", "Task`1", module, mscorlib, false);
            taskTGen.GenericParameters.Add(new GenericParameter("TResult", taskTGen));

            var getResOpen = new MethodReference("GetResults", voidType, wsHelperType) { HasThis = false };
            var gpT = new GenericParameter("T", getResOpen);
            getResOpen.GenericParameters.Add(gpT);
            getResOpen.ReturnType = new GenericInstanceType(taskTGen) { GenericArguments = { gpT } };
            getResOpen.Parameters.Add(new ParameterDefinition(wsBaseType));

            var getResUserData = new GenericInstanceMethod(getResOpen);
            getResUserData.GenericArguments.Add(userDataType);

            var retTaskUserData = new GenericInstanceType(taskTGen) { GenericArguments = { userDataType } };
            var queryUserMethod = new MethodDefinition(
                "StandaloneQueryUserDataAsync",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                retTaskUserData);
            queryUserMethod.Parameters.Add(new ParameterDefinition("ticket", ParameterAttributes.None, strType));

            var il = queryUserMethod.Body.GetILProcessor();
            il.Emit(OpCodes.Ldstr, ldstrs[0]);
            il.Emit(OpCodes.Ldstr, ldstrs[1]);
            il.Emit(OpCodes.Ldstr, ldstrs[2]);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, "");
            il.Emit(OpCodes.Newobj, aoccCtor);
            il.Emit(OpCodes.Call, getResUserData);
            il.Emit(OpCodes.Ret);
            queryUserMethod.Body.MaxStackSize = 6;
            ssoMgrType.Methods.Add(queryUserMethod);
            Console.WriteLine("  Added AsusSsoLoginManager::StandaloneQueryUserDataAsync(string)");
        }

        AssertZeroCoreLibLeak(module, "AsusAPI.dll");
        asm.Write(outputPath);
    }

    private static void HookHttpGuardInStateMachine(TypeDefinition ownerType, string apiLabel, MethodReference guardHttpMethod)
    {
        var sm = ownerType.NestedTypes.FirstOrDefault(t => t.Name.StartsWith("<Start>d__", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"{ownerType.FullName}.<Start> state machine not found.");
        var moveNext = sm.Methods.First(m => m.Name == "MoveNext" && m.HasBody);
        moveNext.Body.SimplifyMacros();
        var il = moveNext.Body.GetILProcessor();

        var postGetResult = moveNext.Body.Instructions.FirstOrDefault(i =>
            i.OpCode == OpCodes.Call &&
            i.Operand is MethodReference mr &&
            mr.Name == "GetResult" &&
            mr.DeclaringType.FullName.Contains("HttpResponseMessage", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"TaskAwaiter<HttpResponseMessage>::GetResult not found in {apiLabel}.");

        var parseInstr = moveNext.Body.Instructions.FirstOrDefault(i =>
            i.OpCode == OpCodes.Call &&
            i.Operand is MethodReference mr &&
            mr.DeclaringType.FullName == "Windows.Data.Json.JsonObject" &&
            mr.Name == "Parse")
            ?? throw new InvalidOperationException($"JsonObject.Parse not found in {apiLabel}.");

        // Neutralize the inner ReadAsStringAsync await state branch cleanly before replacing instructions
        if (apiLabel == "MemberToken")
        {
            var state1Beq = moveNext.Body.Instructions.FirstOrDefault(i =>
                i.OpCode == OpCodes.Beq &&
                i.Previous != null &&
                (i.Previous.OpCode == OpCodes.Ldc_I4_1 || (i.Previous.OpCode == OpCodes.Ldc_I4 && i.Previous.Operand is int iv && iv == 1)) &&
                i.Previous.Previous != null &&
                i.Previous.Previous.OpCode == OpCodes.Ldloc &&
                i.Previous.Previous.Operand == moveNext.Body.Variables[0])
                ?? throw new InvalidOperationException("state 1 beq dispatch not found in MemberToken.Start.");
            var p2 = state1Beq.Previous!;
            var p1 = p2.Previous!;
            il.Remove(p1);
            il.Remove(p2);
            il.Remove(state1Beq);
        }
        else
        {
            var swInstr = moveNext.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Switch);
            if (swInstr?.Operand is Instruction[] swTargets && swTargets.Length >= 3)
            {
                var safeLeave = moveNext.Body.Instructions.FirstOrDefault(i =>
                    i.OpCode == OpCodes.Leave &&
                    i.Next != null && i.Next.OpCode == OpCodes.Dup);
                swTargets[2] = safeLeave ?? swInstr.Next!;
            }
        }

        var toRemove = new List<Instruction>();
        for (var cur = postGetResult.Next; cur != null && cur != parseInstr; cur = cur.Next)
        {
            toRemove.Add(cur);
        }
        foreach (var rem in toRemove)
        {
            il.Remove(rem);
        }

        var ldLabel = il.Create(OpCodes.Ldstr, apiLabel);
        var callGuard = il.Create(OpCodes.Call, guardHttpMethod);
        il.InsertAfter(postGetResult, ldLabel);
        il.InsertAfter(ldLabel, callGuard);

        moveNext.Body.MaxStackSize = Math.Max(moveNext.Body.MaxStackSize, 8);
        moveNext.Body.OptimizeMacros();
        Console.WriteLine($"  Hooked non-encrypted HTTP response guard in {apiLabel}.<Start>");
    }

    private static void ReplaceBodyWithCall0(MethodDefinition method, MethodReference target)
    {
        method.Body = new MethodBody(method);
        var il = method.Body.GetILProcessor();
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);
        method.Body.MaxStackSize = 2;
    }

    private static void ReplaceBodyWithCall1(MethodDefinition method, MethodReference target)
    {
        method.Body = new MethodBody(method);
        var il = method.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);
        method.Body.MaxStackSize = 2;
    }

    private static void ReplaceBodyWithStringConst(MethodDefinition method, string value)
    {
        method.Body = new MethodBody(method);
        var il = method.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, value);
        il.Emit(OpCodes.Ret);
        method.Body.MaxStackSize = 1;
    }

    private static TypeDefinition BuildStandaloneRuntimeType(
        ModuleDefinition module,
        AssemblyNameReference mscorlib,
        out MethodDefinition getDataDirMethod,
        out MethodDefinition setSettingMethod,
        out MethodDefinition getSettingObjMethod,
        out MethodDefinition getSettingIntMethod,
        out MethodDefinition getSettingStrMethod,
        out MethodDefinition hasSettingMethod,
        out MethodDefinition removeSettingMethod,
        out FieldDefinition cachedTokenField,
        out MethodDefinition guardHttpMethod)
    {
        var objType = module.TypeSystem.Object;
        var strType = module.TypeSystem.String;
        var intType = module.TypeSystem.Int32;
        var boolType = module.TypeSystem.Boolean;
        var voidType = module.TypeSystem.Void;

        var rt = new TypeDefinition(
            "AsusApi",
            "StandaloneRuntime",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            objType);

        // Dictionary<string, object>
        var dictOpen = new TypeReference("System.Collections.Generic", "Dictionary`2", module, mscorlib, false);
        dictOpen.GenericParameters.Add(new GenericParameter("TKey", dictOpen));
        dictOpen.GenericParameters.Add(new GenericParameter("TValue", dictOpen));
        var dictStrObj = new GenericInstanceType(dictOpen);
        dictStrObj.GenericArguments.Add(strType);
        dictStrObj.GenericArguments.Add(objType);

        var dictCtorOpen = new MethodReference(".ctor", voidType, dictStrObj) { HasThis = true };
        var dictSetItem = new MethodReference("set_Item", voidType, dictStrObj) { HasThis = true };
        dictSetItem.Parameters.Add(new ParameterDefinition(dictOpen.GenericParameters[0]));
        dictSetItem.Parameters.Add(new ParameterDefinition(dictOpen.GenericParameters[1]));

        var dictTryGet = new MethodReference("TryGetValue", boolType, dictStrObj) { HasThis = true };
        dictTryGet.Parameters.Add(new ParameterDefinition(dictOpen.GenericParameters[0]));
        dictTryGet.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.Out, new ByReferenceType(dictOpen.GenericParameters[1])));

        var dictContains = new MethodReference("ContainsKey", boolType, dictStrObj) { HasThis = true };
        dictContains.Parameters.Add(new ParameterDefinition(dictOpen.GenericParameters[0]));

        var dictRemove = new MethodReference("Remove", boolType, dictStrObj) { HasThis = true };
        dictRemove.Parameters.Add(new ParameterDefinition(dictOpen.GenericParameters[0]));

        var syncField = new FieldDefinition("_sync", FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly, objType);
        var mapField = new FieldDefinition("_settings", FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly, dictStrObj);
        cachedTokenField = new FieldDefinition("CachedMemberToken", FieldAttributes.Public | FieldAttributes.Static, strType);

        rt.Fields.Add(syncField);
        rt.Fields.Add(mapField);
        rt.Fields.Add(cachedTokenField);

        var objCtor = new MethodReference(".ctor", voidType, objType) { HasThis = true };
        var monitorType = new TypeReference("System.Threading", "Monitor", module, mscorlib, false);
        var monEnter = new MethodReference("Enter", voidType, monitorType) { HasThis = false };
        monEnter.Parameters.Add(new ParameterDefinition(objType));
        monEnter.Parameters.Add(new ParameterDefinition("lockTaken", ParameterAttributes.None, new ByReferenceType(boolType)));
        var monExit = new MethodReference("Exit", voidType, monitorType) { HasThis = false };
        monExit.Parameters.Add(new ParameterDefinition(objType));

        // .cctor
        var cctor = new MethodDefinition(".cctor",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            voidType);
        {
            var il = cctor.Body.GetILProcessor();
            il.Emit(OpCodes.Newobj, objCtor);
            il.Emit(OpCodes.Stsfld, syncField);
            il.Emit(OpCodes.Newobj, dictCtorOpen);
            il.Emit(OpCodes.Stsfld, mapField);
            il.Emit(OpCodes.Ldstr, "");
            il.Emit(OpCodes.Stsfld, cachedTokenField);
            il.Emit(OpCodes.Ret);
            cctor.Body.MaxStackSize = 2;
        }
        rt.Methods.Add(cctor);

        // GetDataDir()
        getDataDirMethod = new MethodDefinition("GetDataDir", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, strType);
        EmitReturnStandaloneDataDir(module, getDataDirMethod);
        rt.Methods.Add(getDataDirMethod);

        // SetSetting(string key, object value)
        setSettingMethod = new MethodDefinition("SetSetting", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, voidType);
        setSettingMethod.Parameters.Add(new ParameterDefinition("key", ParameterAttributes.None, strType));
        setSettingMethod.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, objType));
        {
            setSettingMethod.Body.InitLocals = true;
            var lockVar = new VariableDefinition(boolType);
            setSettingMethod.Body.Variables.Add(lockVar);
            var il = setSettingMethod.Body.GetILProcessor();
            var endRet = il.Create(OpCodes.Ret);
            var tryStart = il.Create(OpCodes.Ldsfld, syncField);
            var finStart = il.Create(OpCodes.Ldloc, lockVar);
            var finEnd = il.Create(OpCodes.Endfinally);

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Brfalse, endRet));

            il.Append(tryStart);
            il.Append(il.Create(OpCodes.Ldloca, lockVar));
            il.Append(il.Create(OpCodes.Call, monEnter));
            il.Append(il.Create(OpCodes.Ldsfld, mapField));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Callvirt, dictSetItem));
            il.Append(il.Create(OpCodes.Leave, endRet));

            il.Append(finStart);
            il.Append(il.Create(OpCodes.Brfalse, finEnd));
            il.Append(il.Create(OpCodes.Ldsfld, syncField));
            il.Append(il.Create(OpCodes.Call, monExit));
            il.Append(finEnd);
            il.Append(endRet);

            setSettingMethod.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            {
                TryStart = tryStart,
                TryEnd = finStart,
                HandlerStart = finStart,
                HandlerEnd = endRet
            });
            setSettingMethod.Body.MaxStackSize = 4;
            setSettingMethod.Body.OptimizeMacros();
        }
        rt.Methods.Add(setSettingMethod);

        // GetSettingObj(string key) -> object (null if missing)
        getSettingObjMethod = new MethodDefinition("GetSettingObj", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, objType);
        getSettingObjMethod.Parameters.Add(new ParameterDefinition("key", ParameterAttributes.None, strType));
        {
            getSettingObjMethod.Body.InitLocals = true;
            var lockVar = new VariableDefinition(boolType);
            var valVar = new VariableDefinition(objType);
            getSettingObjMethod.Body.Variables.Add(lockVar);
            getSettingObjMethod.Body.Variables.Add(valVar);
            var il = getSettingObjMethod.Body.GetILProcessor();

            var retVal = il.Create(OpCodes.Ldloc, valVar);
            var tryStart = il.Create(OpCodes.Ldsfld, syncField);
            var finStart = il.Create(OpCodes.Ldloc, lockVar);
            var finEnd = il.Create(OpCodes.Endfinally);

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Brfalse, retVal));

            il.Append(tryStart);
            il.Append(il.Create(OpCodes.Ldloca, lockVar));
            il.Append(il.Create(OpCodes.Call, monEnter));
            il.Append(il.Create(OpCodes.Ldsfld, mapField));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldloca, valVar));
            il.Append(il.Create(OpCodes.Callvirt, dictTryGet));
            il.Append(il.Create(OpCodes.Pop));
            il.Append(il.Create(OpCodes.Leave, retVal));

            il.Append(finStart);
            il.Append(il.Create(OpCodes.Brfalse, finEnd));
            il.Append(il.Create(OpCodes.Ldsfld, syncField));
            il.Append(il.Create(OpCodes.Call, monExit));
            il.Append(finEnd);

            il.Append(retVal);
            il.Append(il.Create(OpCodes.Ret));

            getSettingObjMethod.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            {
                TryStart = tryStart,
                TryEnd = finStart,
                HandlerStart = finStart,
                HandlerEnd = retVal
            });
            getSettingObjMethod.Body.MaxStackSize = 4;
            getSettingObjMethod.Body.OptimizeMacros();
        }
        rt.Methods.Add(getSettingObjMethod);

        // GetSettingInt(string key) -> int
        var convertType = new TypeReference("System", "Convert", module, mscorlib, false);
        var toInt32Obj = new MethodReference("ToInt32", intType, convertType) { HasThis = false };
        toInt32Obj.Parameters.Add(new ParameterDefinition(objType));

        getSettingIntMethod = new MethodDefinition("GetSettingInt", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, intType);
        getSettingIntMethod.Parameters.Add(new ParameterDefinition("key", ParameterAttributes.None, strType));
        {
            getSettingIntMethod.Body.InitLocals = true;
            var objVar = new VariableDefinition(objType);
            getSettingIntMethod.Body.Variables.Add(objVar);
            var il = getSettingIntMethod.Body.GetILProcessor();
            var retZero = il.Create(OpCodes.Ldc_I4_0);

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Call, getSettingObjMethod));
            il.Append(il.Create(OpCodes.Stloc, objVar));
            il.Append(il.Create(OpCodes.Ldloc, objVar));
            il.Append(il.Create(OpCodes.Brfalse, retZero));
            il.Append(il.Create(OpCodes.Ldloc, objVar));
            il.Append(il.Create(OpCodes.Call, toInt32Obj));
            il.Append(il.Create(OpCodes.Ret));
            il.Append(retZero);
            il.Append(il.Create(OpCodes.Ret));
            getSettingIntMethod.Body.MaxStackSize = 2;
            getSettingIntMethod.Body.OptimizeMacros();
        }
        rt.Methods.Add(getSettingIntMethod);

        // GetSettingStr(string key) -> string (null if missing)
        var objToStr = new MethodReference("ToString", strType, objType) { HasThis = true };
        getSettingStrMethod = new MethodDefinition("GetSettingStr", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, strType);
        getSettingStrMethod.Parameters.Add(new ParameterDefinition("key", ParameterAttributes.None, strType));
        {
            getSettingStrMethod.Body.InitLocals = true;
            var objVar = new VariableDefinition(objType);
            getSettingStrMethod.Body.Variables.Add(objVar);
            var il = getSettingStrMethod.Body.GetILProcessor();
            var retNull = il.Create(OpCodes.Ldnull);

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Call, getSettingObjMethod));
            il.Append(il.Create(OpCodes.Stloc, objVar));
            il.Append(il.Create(OpCodes.Ldloc, objVar));
            il.Append(il.Create(OpCodes.Brfalse, retNull));
            il.Append(il.Create(OpCodes.Ldloc, objVar));
            il.Append(il.Create(OpCodes.Callvirt, objToStr));
            il.Append(il.Create(OpCodes.Ret));
            il.Append(retNull);
            il.Append(il.Create(OpCodes.Ret));
            getSettingStrMethod.Body.MaxStackSize = 2;
            getSettingStrMethod.Body.OptimizeMacros();
        }
        rt.Methods.Add(getSettingStrMethod);

        // HasSetting(string key) -> bool
        hasSettingMethod = new MethodDefinition("HasSetting", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, boolType);
        hasSettingMethod.Parameters.Add(new ParameterDefinition("key", ParameterAttributes.None, strType));
        {
            var il = hasSettingMethod.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, getSettingObjMethod);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Cgt_Un);
            il.Emit(OpCodes.Ret);
            hasSettingMethod.Body.MaxStackSize = 2;
        }
        rt.Methods.Add(hasSettingMethod);

        // RemoveSetting(string key) -> void
        removeSettingMethod = new MethodDefinition("RemoveSetting", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, voidType);
        removeSettingMethod.Parameters.Add(new ParameterDefinition("key", ParameterAttributes.None, strType));
        {
            removeSettingMethod.Body.InitLocals = true;
            var lockVar = new VariableDefinition(boolType);
            removeSettingMethod.Body.Variables.Add(lockVar);
            var il = removeSettingMethod.Body.GetILProcessor();
            var endRet = il.Create(OpCodes.Ret);
            var tryStart = il.Create(OpCodes.Ldsfld, syncField);
            var finStart = il.Create(OpCodes.Ldloc, lockVar);
            var finEnd = il.Create(OpCodes.Endfinally);

            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Brfalse, endRet));

            il.Append(tryStart);
            il.Append(il.Create(OpCodes.Ldloca, lockVar));
            il.Append(il.Create(OpCodes.Call, monEnter));
            il.Append(il.Create(OpCodes.Ldsfld, mapField));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Callvirt, dictRemove));
            il.Append(il.Create(OpCodes.Pop));
            il.Append(il.Create(OpCodes.Leave, endRet));

            il.Append(finStart);
            il.Append(il.Create(OpCodes.Brfalse, finEnd));
            il.Append(il.Create(OpCodes.Ldsfld, syncField));
            il.Append(il.Create(OpCodes.Call, monExit));
            il.Append(finEnd);
            il.Append(endRet);

            removeSettingMethod.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
            {
                TryStart = tryStart,
                TryEnd = finStart,
                HandlerStart = finStart,
                HandlerEnd = endRet
            });
            removeSettingMethod.Body.MaxStackSize = 4;
            removeSettingMethod.Body.OptimizeMacros();
        }
        rt.Methods.Add(removeSettingMethod);

        // GuardHttpResponseBody(HttpResponseMessage resp, string apiName) -> string
        var sysNetHttp = module.AssemblyReferences.First(r => r.Name == "System.Net.Http");
        var sysAsm = module.AssemblyReferences.First(r => r.Name == "System");
        var httpRespType = new TypeReference("System.Net.Http", "HttpResponseMessage", module, sysNetHttp, false);
        var httpContentType = new TypeReference("System.Net.Http", "HttpContent", module, sysNetHttp, false);
        var httpStatusType = new TypeReference("System.Net", "HttpStatusCode", module, sysAsm, true);

        var getContent = new MethodReference("get_Content", httpContentType, httpRespType) { HasThis = true };
        var getIsSuccess = new MethodReference("get_IsSuccessStatusCode", boolType, httpRespType) { HasThis = true };
        var getStatusCode = new MethodReference("get_StatusCode", httpStatusType, httpRespType) { HasThis = true };

        var taskTGen = new TypeReference("System.Threading.Tasks", "Task`1", module, mscorlib, false);
        taskTGen.GenericParameters.Add(new GenericParameter("TResult", taskTGen));
        var taskStrType = new GenericInstanceType(taskTGen) { GenericArguments = { strType } };

        var awaiterGen = new TypeReference("System.Runtime.CompilerServices", "TaskAwaiter`1", module, mscorlib, true);
        awaiterGen.GenericParameters.Add(new GenericParameter("TResult", awaiterGen));
        var awaiterStrType = new GenericInstanceType(awaiterGen) { GenericArguments = { strType } };

        var readAsString = new MethodReference("ReadAsStringAsync", taskStrType, httpContentType) { HasThis = true };
        var getAwaiter = new MethodReference("GetAwaiter", new GenericInstanceType(awaiterGen) { GenericArguments = { taskTGen.GenericParameters[0] } }, taskStrType) { HasThis = true };
        var awaiterGetRes = new MethodReference("GetResult", awaiterGen.GenericParameters[0], awaiterStrType) { HasThis = true };

        var strContains = new MethodReference("Contains", boolType, strType) { HasThis = true };
        strContains.Parameters.Add(new ParameterDefinition(strType));

        var strFormat3 = new MethodReference("Format", strType, strType) { HasThis = false };
        strFormat3.Parameters.Add(new ParameterDefinition(strType));
        strFormat3.Parameters.Add(new ParameterDefinition(objType));
        strFormat3.Parameters.Add(new ParameterDefinition(objType));
        strFormat3.Parameters.Add(new ParameterDefinition(objType));

        var invOpType = new TypeReference("System", "InvalidOperationException", module, mscorlib, false);
        var invOpCtor = new MethodReference(".ctor", voidType, invOpType) { HasThis = true };
        invOpCtor.Parameters.Add(new ParameterDefinition(strType));

        guardHttpMethod = new MethodDefinition("GuardHttpResponseBody", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, strType);
        guardHttpMethod.Parameters.Add(new ParameterDefinition("resp", ParameterAttributes.None, httpRespType));
        guardHttpMethod.Parameters.Add(new ParameterDefinition("apiName", ParameterAttributes.None, strType));
        {
            guardHttpMethod.Body.InitLocals = true;
            var bodyVar = new VariableDefinition(strType);
            var awaiterVar = new VariableDefinition(awaiterStrType);
            var codeVar = new VariableDefinition(intType);
            guardHttpMethod.Body.Variables.Add(bodyVar);
            guardHttpMethod.Body.Variables.Add(awaiterVar);
            guardHttpMethod.Body.Variables.Add(codeVar);

            var il = guardHttpMethod.Body.GetILProcessor();
            var storeBody = il.Create(OpCodes.Stloc, bodyVar);
            var retBody = il.Create(OpCodes.Ldloc, bodyVar);

            // string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Callvirt, getContent));
            il.Append(il.Create(OpCodes.Callvirt, readAsString));
            il.Append(il.Create(OpCodes.Callvirt, getAwaiter));
            il.Append(il.Create(OpCodes.Stloc, awaiterVar));
            il.Append(il.Create(OpCodes.Ldloca, awaiterVar));
            il.Append(il.Create(OpCodes.Call, awaiterGetRes));
            il.Append(il.Create(OpCodes.Dup));
            il.Append(il.Create(OpCodes.Brtrue, storeBody));
            il.Append(il.Create(OpCodes.Pop));
            il.Append(il.Create(OpCodes.Ldstr, ""));

            il.Append(storeBody);
            il.Append(il.Create(OpCodes.Ldloc, bodyVar));
            il.Append(il.Create(OpCodes.Ldstr, "\"Content\""));
            il.Append(il.Create(OpCodes.Callvirt, strContains));
            il.Append(il.Create(OpCodes.Brtrue, retBody));

            // Otherwise throw clear HTTP status exception: "[{0}] HTTP {1}: {2}"
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Callvirt, getStatusCode));
            il.Append(il.Create(OpCodes.Stloc, codeVar));

            il.Append(il.Create(OpCodes.Ldstr, "[{0}] HTTP {1}: {2}"));
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Ldloc, codeVar));
            il.Append(il.Create(OpCodes.Box, intType));
            il.Append(il.Create(OpCodes.Ldloc, bodyVar));
            il.Append(il.Create(OpCodes.Call, strFormat3));
            il.Append(il.Create(OpCodes.Newobj, invOpCtor));
            il.Append(il.Create(OpCodes.Throw));

            il.Append(retBody);
            il.Append(il.Create(OpCodes.Ret));

            guardHttpMethod.Body.MaxStackSize = 6;
            guardHttpMethod.Body.OptimizeMacros();
        }
        rt.Methods.Add(guardHttpMethod);
        AddResponseObserver(module, rt);

        return rt;
    }
}
