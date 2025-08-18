using System.Text.Json.Serialization;
using Amethyst.ViewModels.DesignPages;

namespace Amethyst.ViewModels;

[JsonSerializable(typeof(List<PageBaseViewModel>))]
[JsonSerializable(typeof(List<FontIconInfo>))]
[JsonSerializable(typeof(List<FAControlsGroupItem>))]
internal partial class FAControlsJsonSerializerContext : JsonSerializerContext
{
}
