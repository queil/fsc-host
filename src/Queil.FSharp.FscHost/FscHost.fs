namespace Queil.FSharp.FscHost

open NuGet.Configuration
open Queil.FSharp.Hashing
open System.Runtime.Loader
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Text
open System
open System.IO
open System.Reflection
open System.Runtime.InteropServices

[<RequireQualifiedAccess>]
module private Const =
    [<Literal>]
    let FschDir = ".fsch"

    [<Literal>]
    let FschDeps = "fsch.deps"

    [<Literal>]
    let FschFrameworkRefs = "fsch.fxrefs"

    [<Literal>]
    let InlineFsx = "inline.fsx"

type Script =
    | File of path: string
    | Inline of body: string

type Member<'a> = Path of string

type CompilerOptions =
    {
        Args: string -> string list -> CompilerOptions -> string list
        IncludeHostEntryAssembly: bool
        LangVersion: string option
        Target: string
        TargetProfile: string
        WarningLevel: int
        Symbols: string list
        Standalone: bool
    }

    static member Default =
        {
            Args =
                fun scriptPath refs opts ->
                    [
                        "-a"
                        scriptPath
                        $"--targetprofile:%s{opts.TargetProfile}"
                        $"--target:%s{opts.Target}"
                        $"--warn:%i{opts.WarningLevel}"
                        yield! refs
                        match opts.IncludeHostEntryAssembly with
                        | true -> $"-r:%s{Assembly.GetEntryAssembly().GetName().Name}"
                        | _ -> ()
                        match opts.LangVersion with
                        | Some ver -> $"--langversion:%s{ver}"
                        | _ -> ()
                        for s in opts.Symbols do
                            $"--define:%s{s}"
                        match opts.Standalone with
                        | true -> "--standalone"
                        | _ -> ()
                    ]
            IncludeHostEntryAssembly = true
            LangVersion = None
            Target = "library"
            TargetProfile = "netcore"
            WarningLevel = 3
            Symbols = []
            Standalone = false
        }

type CompileOutput =
    {
        AssemblyFilePath: string
        Assembly: Lazy<Assembly>
    }

type ScriptCache =
    {
        References: string list
        FrameworkReferences: string list
        SourceFiles: string list
        FilePath: string
    }

    static member Default =
        {
            References = []
            FrameworkReferences = []
            SourceFiles = []
            FilePath = ""
        }

    static member Load(path: string) =
        path
        |> File.ReadAllLines
        |> Seq.fold
            (fun x s ->
                match s.Split "#" |> Seq.toList with
                | [ "n"; v ] ->
                    { x with
                        References = v :: x.References
                    }
                | [ "s"; v ] ->
                    { x with
                        SourceFiles = v :: x.SourceFiles
                    }
                | _ -> failwith $"Could not parse line: %s{s} in file: %s{path}")
            ScriptCache.Default
        |> fun x ->
            let fxRefsPath = Path.Combine(Path.GetDirectoryName path, Const.FschFrameworkRefs)

            { x with
                FilePath = path
                FrameworkReferences =
                    if File.Exists fxRefsPath then
                        File.ReadAllLines fxRefsPath |> Array.toList
                    else
                        []
            }

    member cache.Save() =
        [
            yield! cache.SourceFiles |> Seq.map (fun v -> $"s#{v}")
            yield! cache.References |> Seq.map (fun v -> $"n#{v}")
        ]
        |> Seq.sort
        |> fun lines -> File.WriteAllLines(cache.FilePath, lines)

        let fxRefsPath =
            Path.Combine(Path.GetDirectoryName cache.FilePath, Const.FschFrameworkRefs)

        match cache.FrameworkReferences with
        | [] -> File.Delete fxRefsPath
        | refs -> File.WriteAllLines(fxRefsPath, refs)

type ScriptContext =
    {
        FilePath: string
        Dir: string
        OutputRootDir: string
        OutputVersionDir: string
        LockFilePath: string
    }

type Options =
    {
        Compiler: CompilerOptions
        UseCache: bool
        OutputDir: string
        Verbose: bool
        Logger: (string -> unit) option
        LogListTypes: bool
        AutoLoadNugetReferences: bool
    }

    static member Default =
        {
            Compiler = CompilerOptions.Default
            UseCache = false
            OutputDir = Path.Combine(Path.GetTempPath(), Const.FschDir)
            Verbose = false
            Logger = None
            LogListTypes = false
            AutoLoadNugetReferences = true
        }

[<RequireQualifiedAccess>]
module CompilerHost =
    open Errors

    module private Internals =
        let checker = FSharpChecker.Create(parallelReferenceResolution = true)

        let hostSdkDir =
            lazy
                (try
                    let runtimeDir = RuntimeEnvironment.GetRuntimeDirectory()
                    let dotnetRoot = Path.GetFullPath(Path.Combine(runtimeDir, "..", "..", ".."))
                    let sdkRoot = Path.Combine(dotnetRoot, "sdk")

                    if not (Directory.Exists sdkRoot) then
                        None
                    else
                        Directory.GetDirectories sdkRoot
                        |> Array.choose (fun dir ->
                            let name = Path.GetFileName dir

                            let release, isRelease =
                                match name.Split('-', 2) with
                                | [| v; _ |] -> v, false
                                | _ -> name, true

                            match Version.TryParse release with
                            | true, v when
                                v.Major = Environment.Version.Major
                                && File.Exists(Path.Combine(dir, "Microsoft.NETCoreSdk.BundledVersions.props"))
                                ->
                                Some((v, isRelease), dir)
                            | _ -> None)
                        |> Array.sortByDescending fst
                        |> Array.tryHead
                        |> Option.map snd
                 with _ ->
                     None)

        let frameworkReferences (projOptions: FSharpProjectOptions) =
            let refs =
                projOptions.OtherOptions
                |> Array.choose (fun o -> if o.StartsWith "-r:" then Some o[3..] else None)

            let refPackDir =
                refs
                |> Array.tryFind (fun r -> Path.GetFileName r = "System.Runtime.dll")
                |> Option.map Path.GetDirectoryName

            let fsharpCore =
                refs |> Array.tryFind (fun r -> Path.GetFileName r = "FSharp.Core.dll")

            match refPackDir, fsharpCore with
            | Some dir, Some fsharpCore when projOptions.OtherOptions |> Array.contains "--noframework" ->
                [ yield! Directory.GetFiles(dir, "*.dll") |> Array.sort; fsharpCore ]
            | _ -> []

        let ensureScriptFile (outputRootDir: string) (script: Script) =
            let getScriptFilePath =
                function
                | File path ->
                    let hashes = (path, None) ||> Hash.fileHash

                    let path =
                        if Path.IsPathRooted path then
                            path
                        else
                            Path.GetFullPath path

                    let scriptDir = Path.GetDirectoryName path

                    {
                        FilePath = path
                        Dir = scriptDir
                        OutputRootDir = hashes.HashedScriptDir outputRootDir
                        OutputVersionDir = hashes.HashedScriptVersionDir outputRootDir
                        LockFilePath =
                            Path.Combine(Path.GetTempPath(), Const.FschDir, "lock", Hash.shortHash scriptDir + ".lock")
                    }

                | Inline body ->
                    let shallowHash = body |> Hash.sha256 |> Hash.short
                    let scriptDir = Path.Combine(outputRootDir, "__inline", shallowHash)
                    let filePath = Path.Combine(scriptDir, Const.InlineFsx)
                    let hashes = (filePath, Some shallowHash) ||> Hash.fileHash

                    {
                        FilePath = filePath
                        Dir = scriptDir
                        OutputRootDir = hashes.HashedScriptDir outputRootDir
                        OutputVersionDir = hashes.HashedScriptVersionDir outputRootDir
                        LockFilePath =
                            Path.Combine(Path.GetTempPath(), Const.FschDir, "lock", Hash.shortHash scriptDir + ".lock")
                    }


            let createInlineScriptFile (filePath: string) =
                function
                | Inline body ->
                    filePath |> Path.GetDirectoryName |> Directory.CreateDirectory |> ignore
                    File.WriteAllText(filePath, body)
                | _ -> ()

            let ctx = script |> getScriptFilePath

            script |> createInlineScriptFile ctx.FilePath

            ctx

        let compileScript (rootFilePath: string) (metadata: ScriptCache) (options: Options) : Async<CompileOutput> =
            let log = options.Logger |> Option.defaultValue ignore
            let asmLoadContext = AssemblyLoadContext("script", true)

            asmLoadContext.add_Resolving (fun ctx (name: AssemblyName) ->
                if name.Name = "FSharp.Core" then
                    let tfm = $"net{Environment.Version.Major}.{Environment.Version.Minor}"

                    let nugetHome =
                        let settings = Settings.LoadDefaultSettings(null)
                        Path.Combine(SettingsUtility.GetGlobalPackagesFolder(settings), "fsharp.core")

                    if Directory.Exists(nugetHome) then
                        Directory.GetDirectories(nugetHome)
                        |> Array.sortByDescending (fun d ->
                            let v = Path.GetFileName(d).Split('.')

                            match v with
                            | [| a; b; c |] ->
                                match Int32.TryParse(a), Int32.TryParse(b), Int32.TryParse(c) with
                                | (true, a), (true, b), (true, c) -> (a, b, c)
                                | _ -> (0, 0, 0)
                            | _ -> (0, 0, 0))
                        |> Array.tryHead
                        |> Option.bind (fun dir ->
                            let preferred = Path.Combine(dir, "lib", tfm, "FSharp.Core.dll")

                            if File.Exists(preferred) then
                                Some preferred
                            else
                                Directory.GetFiles(dir, "FSharp.Core.dll", SearchOption.AllDirectories)
                                |> Array.tryHead)
                        |> Option.map ctx.LoadFromAssemblyPath
                        |> Option.defaultValue null
                    else
                        null
                else
                    null)

            let getCompileOutput dllPath =
                {
                    AssemblyFilePath = dllPath
                    Assembly =
                        Lazy<Assembly>(fun () ->
                            if options.AutoLoadNugetReferences then
                                metadata.References
                                |> Seq.iter (fun path ->
                                    log $"Loading assembly: %s{path}"
                                    path |> asmLoadContext.LoadFromAssemblyPath |> ignore)

                            dllPath |> Path.GetFullPath |> asmLoadContext.LoadFromAssemblyPath)
                }

            async {

                let outputDllName =
                    if options.UseCache then
                        let hash =
                            Hash.deepSourceHash
                                (rootFilePath |> File.ReadAllText |> Hash.sha256 |> Hash.short)
                                metadata.SourceFiles

                        Path.Combine(options.OutputDir.TrimEnd('\\', '/'), $"{hash}.dll")
                    else
                        $"{Path.GetTempFileName()}.dll"

                match outputDllName with
                | path when File.Exists path ->
                    log $"Found cached assembly: %s{path}"
                    log $"Cached deps file: %s{metadata.FilePath}"
                    return getCompileOutput path

                | path ->

                    let refs =
                        [
                            if not metadata.FrameworkReferences.IsEmpty then
                                "--noframework"
                            yield! metadata.FrameworkReferences @ metadata.References |> Seq.map (sprintf "-r:%s")
                        ]

                    let compilerArgs =
                        [
                            yield! options.Compiler.Args rootFilePath refs options.Compiler
                            $"--out:{path}"
                        ]

                    log (sprintf "Compiling with args: %s" (compilerArgs |> String.concat " "))
                    let! errors, _ = checker.Compile(compilerArgs |> List.toArray, "fsch-getAssembly")

                    match errors with
                    | xs when xs |> Array.exists (fun x -> x.Severity = FSharpDiagnosticSeverity.Error) ->
                        let errors = errors |> Seq.map string
                        raise (ScriptCompileError errors)
                    | xs -> xs |> Seq.iter (string >> log)

                    let compileOutput = getCompileOutput outputDllName

                    if options.LogListTypes then
                        compileOutput.Assembly.Value.GetTypes() |> Seq.iter (fun t -> log t.FullName)

                    return compileOutput
            }

    open Internals
    open Queil.FSharp.DependencyManager.Paket
    open System.Text.Json
    open System.Text.Json.Serialization

    let acquireLock
        (lockFilePath: string)
        (timeout: TimeSpan)
        (log: string -> unit)
        (config: Configuration)
        : Async<IDisposable> =

        let stopwatch = Diagnostics.Stopwatch.StartNew()
        let jsonOptions = JsonSerializerOptions()
        jsonOptions.WriteIndented <- true
        jsonOptions.DefaultIgnoreCondition <- JsonIgnoreCondition.WhenWritingDefault
        let mutable stream = None

        async {

            while stream.IsNone && stopwatch.Elapsed < timeout do
                try
                    FileInfo lockFilePath |> _.DirectoryName |> Directory.CreateDirectory |> ignore

                    let fs =
                        new FileStream(lockFilePath, FileMode.Create, FileAccess.Write, FileShare.Read)

                    do! JsonSerializer.SerializeAsync(fs, config, jsonOptions) |> Async.AwaitTask
                    do! fs.FlushAsync() |> Async.AwaitTask
                    stream <- Some fs
                with :? IOException as exn ->
                    log exn.Message
                    log $"Waiting to acquire lock on {lockFilePath}"
                    do! Async.Sleep 1000

            match stream with
            | Some fs ->
                return
                    { new IDisposable with
                        member _.Dispose() =
                            fs.Dispose()
                            File.Delete lockFilePath
                    }
            | None ->
                raise (TimeoutException $"Could not acquire lock on {lockFilePath} within {timeout}")

                return
                    { new IDisposable with
                        member _.Dispose() = ()
                    }
        }


    let getAssembly (options: Options) (script: Script) : Async<CompileOutput> =

        let log = options.Logger |> Option.defaultValue ignore

        async {
            let ctx = script |> ensureScriptFile options.OutputDir

            log $"Root file path: %s{ctx.FilePath}"
            log $"Script dir: %s{ctx.Dir}"
            log $"Cache dir: %s{ctx.OutputVersionDir}"
            log $"Lock file: %s{ctx.LockFilePath}"

            match script with
            | Inline _ -> Directory.CreateDirectory ctx.Dir |> ignore
            | _ -> ()

            Directory.CreateDirectory ctx.OutputVersionDir |> ignore

            let cacheDepsFilePath = Path.Combine(ctx.OutputVersionDir, Const.FschDeps)

            let lockContent =
                { Configuration.Default with
                    RootScriptFilePath = Some ctx.FilePath
                    OutputRootDir = options.OutputDir
                    Verbose = options.Verbose
                    IsDefault = false
                    ScriptOutputRootDir = Some ctx.OutputRootDir
                    ScriptOutputVersionDir = Some ctx.OutputVersionDir
                }

            use! _lock = acquireLock ctx.LockFilePath (TimeSpan.FromMinutes 1.0) log lockContent

            let! metadataResult =
                async {

                    let buildMetadata () =
                        async {
                            let source = File.ReadAllText ctx.FilePath |> SourceText.ofString

                            let sdkDir = hostSdkDir.Value

                            match sdkDir with
                            | Some dir -> log $"SDK dir: %s{dir}"
                            | None -> log "SDK dir: default"

                            let! projOptions, errors =
                                checker.GetProjectOptionsFromScript(
                                    ctx.FilePath,
                                    source,
                                    previewEnabled = true,
                                    ?sdkDirOverride = sdkDir,
                                    otherFlags =
                                        [|
                                            for s in options.Compiler.Symbols do
                                                $"--define:%s{s}"
                                        |]
                                )

                            match errors with
                            | [] ->
                                let metadata =
                                    { ScriptCache.Default with
                                        FilePath = cacheDepsFilePath
                                        FrameworkReferences =
                                            match sdkDir with
                                            | Some _ -> frameworkReferences projOptions
                                            | None -> []
                                        SourceFiles =
                                            projOptions.SourceFiles |> Seq.except [ ctx.FilePath ] |> Seq.toList
                                    }

                                log "Source files:"

                                for sf in projOptions.SourceFiles do
                                    log $"  %s{sf}"

                                if options.Compiler.Standalone then
                                    return Ok metadata
                                else
                                    return
                                        Ok
                                            { metadata with
                                                References =
                                                    projOptions.SourceFiles
                                                    |> Seq.collect File.ReadAllLines
                                                    |> Seq.choose (function
                                                        | Utils.ParseRegex """^#r @?"(.*\.dll)"\s?$""" [ dllPath ] ->
                                                            Some dllPath
                                                        | _ -> None)
                                                    |> Seq.map (function
                                                        | p when Path.IsPathRooted p -> p
                                                        | p -> Path.GetFullPath(Path.Combine(ctx.Dir, p)))
                                                    |> Seq.distinct
                                                    |> Seq.toList
                                            }
                            | errors -> return Error errors
                        }

                    if File.Exists cacheDepsFilePath then
                        return Ok(ScriptCache.Load cacheDepsFilePath)
                    else
                        return! buildMetadata ()
                }

            let originalDir = Directory.GetCurrentDirectory()

            try
                match metadataResult with
                | Ok metadata ->
                    Directory.SetCurrentDirectory ctx.Dir
                    metadata.Save()

                    return!
                        compileScript
                            ctx.FilePath
                            metadata
                            { options with
                                OutputDir = ctx.OutputVersionDir
                            }
                | Error errors ->
                    let errors = errors |> Seq.map string
                    return raise (ScriptParseError errors)
            finally
                Directory.SetCurrentDirectory originalDir
        }

    let getMember<'a> (options: Options) (Path pathA: Member<'a>) (script: Script) : Async<'a> =
        async {
            let! output = script |> getAssembly options
            return output.Assembly.Value |> Member.get pathA
        }

    let getMember2<'a, 'b>
        (options: Options)
        (Path pathA: Member<'a>)
        (Path pathB: Member<'b>)
        (script: Script)
        : Async<'a * 'b> =
        async {
            let! output = script |> getAssembly options
            return output.Assembly.Value |> Member.get<'a> pathA, output.Assembly.Value |> Member.get<'b> pathB
        }

    let getMember3<'a, 'b, 'c>
        (options: Options)
        (Path pathA: Member<'a>)
        (Path pathB: Member<'b>)
        (Path pathC: Member<'c>)
        (script: Script)
        : Async<'a * 'b * 'c> =
        async {
            let! output = script |> getAssembly options

            return
                output.Assembly.Value |> Member.get<'a> pathA,
                output.Assembly.Value |> Member.get<'b> pathB,
                output.Assembly.Value |> Member.get<'c> pathC
        }

    let getMember4<'a, 'b, 'c, 'd>
        (options: Options)
        (Path pathA: Member<'a>)
        (Path pathB: Member<'b>)
        (Path pathC: Member<'c>)
        (Path pathD: Member<'d>)
        (script: Script)
        : Async<'a * 'b * 'c * 'd> =
        async {
            let! output = script |> getAssembly options

            return
                output.Assembly.Value |> Member.get<'a> pathA,
                output.Assembly.Value |> Member.get<'b> pathB,
                output.Assembly.Value |> Member.get<'c> pathC,
                output.Assembly.Value |> Member.get<'d> pathD
        }
