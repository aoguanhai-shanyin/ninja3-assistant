using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ninja3Worker;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(DailyProgress.Progress))]
[JsonSerializable(typeof(DailyProgress.DeadlineProgress))]
[JsonSerializable(typeof(DailyProgress.RiceProgress))]
[JsonSerializable(typeof(DailyProgress.PetProgress))]
[JsonSerializable(typeof(DailyProgress.QuizProgress))]
[JsonSerializable(typeof(DailyProgress.RegionalBossProgress))]
[JsonSerializable(typeof(DailyProgress.AbyssProgress))]
[JsonSerializable(typeof(HayabusaBoards.Board[]))]
[JsonSerializable(typeof(WeekendModel.Manifest))]
internal partial class WorkerDataJson : JsonSerializerContext;
