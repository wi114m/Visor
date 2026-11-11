namespace Visor.Assistant.OpenJarvis;

/// <summary>Settings for the OpenJarvis backend (saved in config.json under "OpenJarvis").</summary>
public sealed class OpenJarvisSettings
{
    /// <summary>The OpenJarvis checkout (the jarvis/ submodule). Empty = found automatically next to Visor.</summary>
    public string RepoPath { get; set; } = "";
    /// <summary>uv.exe, used only to check the install and in the setup hint. Empty = look on PATH.</summary>
    public string UvPath { get; set; } = "";
    /// <summary>Port of `jarvis serve` (always bound to 127.0.0.1).</summary>
    public int Port { get; set; } = 8000;
    /// <summary>Inference engine: ollama, vllm, llamacpp, ...</summary>
    public string Engine { get; set; } = "ollama";
    /// <summary>Model for the agent. Tool use needs at least a 3B model.</summary>
    public string Model { get; set; } = "qwen2.5:3b";
    /// <summary>OpenJarvis agent: orchestrator (tools), simple (chat only), react.</summary>
    public string Agent { get; set; } = "orchestrator";
    /// <summary>Start the backend together with Visor. Off = start it on the first question (saves RAM).</summary>
    public bool AutoStart { get; set; }
    /// <summary>Port of Visor's own tool server that the agent calls to act on the PC (127.0.0.1 only).</summary>
    public int ToolsPort { get; set; } = 8765;

    public void Normalize()
    {
        if (Port is < 1024 or > 65535) Port = 8000;
        if (ToolsPort is < 1024 or > 65535 || ToolsPort == Port) ToolsPort = Port == 8765 ? 8766 : 8765;
        if (string.IsNullOrWhiteSpace(Engine)) Engine = "ollama";
        if (string.IsNullOrWhiteSpace(Model)) Model = "qwen2.5:3b";
        if (string.IsNullOrWhiteSpace(Agent)) Agent = "orchestrator";
        RepoPath = RepoPath.Trim().Trim('"');
        UvPath = UvPath.Trim().Trim('"');
    }
}
