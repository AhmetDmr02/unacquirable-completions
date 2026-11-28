// Tests for the provider layer: JSON merge, FIM templates, chat reply cleanup and request bodies.
//
// To compile and run standalone (no test framework required):
//   set CSC="C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\Roslyn\csc.exe"
//   set NJ=%USERPROFILE%\.nuget\packages\newtonsoft.json\13.0.3\lib\net45\Newtonsoft.Json.dll
//   %CSC% /define:TEST /langversion:9.0 /r:%NJ% /r:System.Net.Http.dll /out:ProvidersTests.exe Providers/*.cs Tests/Providers.Tests.cs
//   copy %NJ% .
//   ProvidersTests.exe
//
// The VSIX build does not define TEST, so this file contributes no types.

#if TEST
using System;
using System.Reflection;
using Newtonsoft.Json.Linq;

namespace UnacquirableCompletions
{
    //stand-in for the VS-dependent Logger so the providers compile on their own
    internal static class Logger
    {
        public static void Log(string category, string message) { }
        public static void LogException(string category, Exception ex) { }
    }

    internal static class CredentialStorage
    {
        public static string GetApiKey(string baseUrl) => null;
        public static (string Username, string Password) Read() => (null, null);
    }

    internal class OptionsPage
    {
        public ProviderPreset Preset { get; set; }
        public ProviderKind ProviderKind { get; set; }
        public string ServerUrl { get; set; }
        public string EndpointPath { get; set; }
        public string Model { get; set; }
        public AuthMode AuthMode { get; set; }
        public string AuthHeaderName { get; set; }
        public FimTemplate FimTemplate { get; set; }
        public string ExtraRequestJson { get; set; }
        public int TimeoutSeconds { get; set; }
    }

    internal static class ProvidersTests
    {
        static int _pass, _fail;

        static int Main()
        {
            // ── JsonMerge ─────────────────────────────────────────────────────────

            var target = JObject.Parse("{\"a\":1,\"options\":{\"x\":1,\"y\":2},\"max_tokens\":64}");
            JsonMerge.Merge(target, JObject.Parse("{\"b\":2,\"options\":{\"y\":3},\"max_tokens\":null}"));
            Check("merge adds new keys", (int)target["b"] == 2);
            Check("merge recurses into objects", (int)target["options"]["x"] == 1 && (int)target["options"]["y"] == 3);
            Check("merge null removes key", target["max_tokens"] == null);

            JsonMerge.TryParseObject("  ", out string err1);
            Check("blank extra JSON is fine", err1 == null);
            JsonMerge.TryParseObject("[1,2]", out string err2);
            Check("array extra JSON is rejected", err2 != null);
            JsonMerge.TryParseObject("{bad", out string err3);
            Check("malformed extra JSON is rejected", err3 != null);

            // ── FimText ───────────────────────────────────────────────────────────

            Check("qwen template",
                FimText.BuildPrompt(FimTemplate.Qwen, "P", "S") == "<|fim_prefix|>P<|fim_suffix|>S<|fim_middle|>");
            Check("codellama template",
                FimText.BuildPrompt(FimTemplate.CodeLlama, "P", "S") == "<PRE> P <SUF>S <MID>");
            Check("none template returns prefix", FimText.BuildPrompt(FimTemplate.None, "P", "S") == "P");
            Check("sentinels stripped", FimText.StripSentinels("return a + b;<|endoftext|>junk") == "return a + b;");
            Check("deepseek end stripped", FimText.StripSentinels("x<｜end▁of▁sentence｜>") == "x");

            // ── ChatPrompt ────────────────────────────────────────────────────────

            Check("fenced reply unwrapped", ChatPrompt.CleanReply("```csharp\nreturn a + b;\n```") == "return a + b;");
            Check("plain reply keeps indentation", ChatPrompt.CleanReply("    x = 1;") == "    x = 1;");
            Check("cursor marker removed", ChatPrompt.CleanReply("a + b;<CURSOR>") == "a + b;");
            Check("user message has marker",
                ChatPrompt.BuildUserMessage("int a = ", ";", true).Contains("int a = <CURSOR>;"));
            Check("user message quotes the current line",
                ChatPrompt.BuildUserMessage("{\n    List", "\n}", true).Contains("`List`"));
            Check("user message notes an empty line",
                ChatPrompt.BuildUserMessage("{\n    ", "\n}", true).Contains("empty line"));
            Check("reply copied from below the cursor is detected",
                ChatPrompt.RepeatsFollowingCode("= GpCostPerTrait && _traitPool.Count > 0",
                    "\n\n    while (currentIP >= GpCostPerTrait && _traitPool.Count > 0)\n    {"));
            Check("new code is not flagged",
                !ChatPrompt.RepeatsFollowingCode("<BirdTrait> picked = new List<BirdTrait>();", "\n    foreach (var s in _strategies)"));
            Check("short replies are not flagged", !ChatPrompt.RepeatsFollowingCode("}", "\n}\n"));

            // ── ProviderConfig.Url ────────────────────────────────────────────────

            var cfg = new ProviderConfig { BaseUrl = "https://api.x.ai/v1/" };
            Check("url joins slashes", cfg.Url("/chat/completions") == "https://api.x.ai/v1/chat/completions");
            Check("url adds missing slash", cfg.Url("models") == "https://api.x.ai/v1/models");
            Check("localhost rewritten to 127.0.0.1 for net472 fast-path",
                HttpProviderBase.PreferLoopbackIpv4("http://localhost:11434/api/generate") == "http://127.0.0.1:11434/api/generate");
            Check("remote host untouched by loopback fast-path",
                HttpProviderBase.PreferLoopbackIpv4("https://api.openai.com/v1/chat/completions") == "https://api.openai.com/v1/chat/completions");

            // ── Request bodies ────────────────────────────────────────────────────

            var req = new CompletionRequest
            {
                Prefix = "int x = ", Suffix = ";", SingleLine = true, MaxTokens = 64,
                Stop = new[] { "\n\n\n", "\n" }, Temperature = 0.2, TopP = null,
            };

            JObject ollama = Payload(new OllamaProvider(Config(ProviderKind.Ollama)), req);
            Check("ollama sends suffix", (string)ollama["suffix"] == ";");
            Check("ollama enables streaming", (bool)ollama["stream"] == true);
            Check("ollama sets default keep_alive", (string)ollama["keep_alive"] == "30m");
            Check("ollama num_predict", (int)ollama["options"]["num_predict"] == 64);
            Check("ollama keeps temperature", (double)ollama["options"]["temperature"] == 0.2);
            Check("ollama omits unset top_p", ollama["options"]["top_p"] == null);
            Check("ollama stop includes newline", ((JArray)ollama["options"]["stop"]).ToString().Contains("\\n"));

            JObject customKeepAlive = Payload(new OllamaProvider(Config(ProviderKind.Ollama)), req);
            JsonMerge.Merge(customKeepAlive, JsonMerge.TryParseObject("{\"keep_alive\":\"2h\"}", out _));
            Check("extra JSON can override keep_alive", (string)customKeepAlive["keep_alive"] == "2h");

            JObject fim = Payload(new OpenAiFimProvider(Config(ProviderKind.OpenAiFim)), req);
            Check("fim none sends prompt + suffix", (string)fim["prompt"] == "int x = " && (string)fim["suffix"] == ";");
            Check("fim max_tokens", (int)fim["max_tokens"] == 64);

            var qwenCfg = Config(ProviderKind.OpenAiFim);
            qwenCfg.FimTemplate = FimTemplate.Qwen;
            JObject qwen = Payload(new OpenAiFimProvider(qwenCfg), req);
            Check("fim template wraps prompt", ((string)qwen["prompt"]).StartsWith("<|fim_prefix|>"));
            Check("fim template omits suffix field", qwen["suffix"] == null);
            Check("fim stops capped at 4", ((JArray)qwen["stop"]).Count <= 4);

            var manyStops = new CompletionRequest { Stop = new[] { "a", "b", "c", "d", "e", "f" } };
            Check("fim stop limit enforced",
                ((JArray)Payload(new OpenAiFimProvider(qwenCfg), manyStops)["stop"]).Count == 4);

            JObject chat = Payload(new OpenAiChatProvider(Config(ProviderKind.OpenAiChat)), req);
            Check("chat sends two messages", ((JArray)chat["messages"]).Count == 2);
            Check("chat sends no stop", chat["stop"] == null);

            JObject swapped = Payload(new OpenAiChatProvider(Config(ProviderKind.OpenAiChat)), req);
            JsonMerge.Merge(swapped, JsonMerge.TryParseObject("{\"max_tokens\":null,\"max_completion_tokens\":200}", out _));
            Check("extra JSON can swap max_tokens for max_completion_tokens",
                swapped["max_tokens"] == null && (int)swapped["max_completion_tokens"] == 200);

            MethodInfo extract = typeof(HttpProviderBase).GetMethod("ExtractErrorMessage", BindingFlags.Static | BindingFlags.NonPublic);
            string Extract(string body) => (string)extract.Invoke(null, new object[] { body });
            Check("error message from object", Extract("{\"error\":{\"message\":\"bad key\"}}") == "bad key");
            Check("error message from gemini array",
                Extract("[{\"error\":{\"code\":400,\"message\":\"Request contains an invalid argument.\",\"status\":\"INVALID_ARGUMENT\"}}]")
                    == "Request contains an invalid argument.");
            Check("plain text error kept", Extract("upstream down") == "upstream down");

            var stale = new OptionsPage { Preset = ProviderPreset.Ollama, ProviderKind = ProviderKind.OpenAiFim, ServerUrl = "http://localhost:11434", Model = "m" };
            Check("preset overrides a stale provider type", ProviderFactory.FromOptions(stale).Kind == ProviderKind.Ollama);
            var custom = new OptionsPage { Preset = ProviderPreset.Custom, ProviderKind = ProviderKind.OpenAiChat, ServerUrl = "http://x", Model = "m" };
            Check("custom keeps the chosen provider type", ProviderFactory.FromOptions(custom).Kind == ProviderKind.OpenAiChat);

            // ── Streaming line parsers & early-stop ───────────────────────────────

            (bool parsed, string delta, bool done) ParseLine(HttpProviderBase p, string line)
            {
                MethodInfo m = typeof(HttpProviderBase).GetMethod("TryParseStreamLine", BindingFlags.Instance | BindingFlags.NonPublic);
                object[] args = { line, null, false };
                bool ok = (bool)m.Invoke(p, args);
                return (ok, (string)args[1], (bool)args[2]);
            }

            var ollamaProv = new OllamaProvider(Config(ProviderKind.Ollama));
            var oChunk1 = ParseLine(ollamaProv, "{\"response\":\"return \",\"done\":false}");
            Check("ollama stream chunk parsed", oChunk1.parsed && oChunk1.delta == "return " && !oChunk1.done);
            var oChunk2 = ParseLine(ollamaProv, "{\"response\":\"x;\",\"done\":true}");
            Check("ollama stream final chunk parsed", oChunk2.parsed && oChunk2.delta == "x;" && oChunk2.done);

            var fimProv = new OpenAiFimProvider(Config(ProviderKind.OpenAiFim));
            Check("sse ignores event header", !ParseLine(fimProv, "event: completion").parsed);
            var fChunk = ParseLine(fimProv, "data: {\"choices\":[{\"text\":\"a + b;\",\"finish_reason\":null}]}");
            Check("fim sse chunk parsed", fChunk.parsed && fChunk.delta == "a + b;" && !fChunk.done);
            var fDone = ParseLine(fimProv, "data: [DONE]");
            Check("fim sse [DONE] parsed", fDone.parsed && fDone.done);

            var chatProv = new OpenAiChatProvider(Config(ProviderKind.OpenAiChat));
            var cChunk = ParseLine(chatProv, "data: {\"choices\":[{\"delta\":{\"content\":\"foo()\"},\"finish_reason\":null}]}");
            Check("chat sse delta parsed", cChunk.parsed && cChunk.delta == "foo()" && !cChunk.done);

            var singleMid = new CompletionRequest { SingleLine = true, MaxLines = 1, AllowLeadingNewline = false };
            Check("single-line mid stops on first newline",
                HttpProviderBase.ShouldStopEarly("a + b;\n", singleMid, isChat: false));
            Check("single-line mid continues before newline",
                !HttpProviderBase.ShouldStopEarly("a + b;", singleMid, isChat: false));

            var singleFresh = new CompletionRequest { SingleLine = true, MaxLines = 1, AllowLeadingNewline = true };
            Check("single-line fresh line survives leading newline",
                !HttpProviderBase.ShouldStopEarly("\n", singleFresh, isChat: false));
            Check("single-line fresh line continues while writing first line",
                !HttpProviderBase.ShouldStopEarly("\n    return a + b;", singleFresh, isChat: false));
            Check("single-line fresh line stops right after first code line",
                HttpProviderBase.ShouldStopEarly("\n    return a + b;\n", singleFresh, isChat: false));
            Check("single-line fresh line stops on double blank newline",
                HttpProviderBase.ShouldStopEarly("\n\n", singleFresh, isChat: false));

            Check("chat fenced single-line waits past opening fence",
                !HttpProviderBase.ShouldStopEarly("```csharp\n", singleMid, isChat: true));
            Check("chat fenced single-line stops after first code line",
                HttpProviderBase.ShouldStopEarly("```csharp\nreturn a + b;\n", singleMid, isChat: true));

            var multi3 = new CompletionRequest { SingleLine = false, MaxLines = 3, AllowLeadingNewline = true };
            Check("multi-line stops at MaxLines",
                HttpProviderBase.ShouldStopEarly("\na\nb\nc\n", multi3, isChat: false));
            Check("multi-line continues before MaxLines",
                !HttpProviderBase.ShouldStopEarly("\na\nb\n", multi3, isChat: false));
            Check("sentinel triggers immediate stop",
                HttpProviderBase.ShouldStopEarly("return x;<|fim_pad|>", multi3, isChat: false));

            Console.WriteLine($"\n{_pass} passed, {_fail} failed.");
            return _fail == 0 ? 0 : 1;
        }

        static ProviderConfig Config(ProviderKind kind)
            => new ProviderConfig { Kind = kind, BaseUrl = "http://localhost", Model = "m" };

        static JObject Payload(HttpProviderBase provider, CompletionRequest req)
        {
            MethodInfo m = typeof(HttpProviderBase).GetMethod("BuildPayload", BindingFlags.Instance | BindingFlags.NonPublic);
            return (JObject)m.Invoke(provider, new object[] { req });
        }

        static void Check(string name, bool ok)
        {
            if (ok) { Console.WriteLine($"  PASS  {name}"); _pass++; }
            else { Console.WriteLine($"  FAIL  {name}"); _fail++; }
        }
    }
}
#endif
