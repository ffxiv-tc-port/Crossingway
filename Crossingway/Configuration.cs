using Crossingway.Common.Ipc;
using Dalamud.Configuration;
using Newtonsoft.Json;

namespace Crossingway;

// 設定檔欄位寫成 null 時沿用預設值，之後的程式碼就不必逐處判空。
[Serializable]
[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
internal class Configuration : IPluginConfiguration
{
	public List<InlayConfiguration> Inlays = new();
	public int Version { get; set; } = 0;
}

[Serializable]
[JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
internal class InlayConfiguration
{
	public bool ClickThrough;
	public int Framerate = 60;
	public Guid Guid;
	public bool Hidden;
	public bool Locked;
	public string Name = "";
	public float Opacity = 100f;
	public bool TypeThrough;
	public string Url = "about:blank";
	public float Zoom = 100f;
	public bool Disabled;
	public string CustomCss = "";
	public bool Muted;
	public bool ActOptimizations;
	public bool Fullscreen;
	public bool HideOutOfCombat;
	public bool HideInPvP;
	public int HideDelay = 0;
}