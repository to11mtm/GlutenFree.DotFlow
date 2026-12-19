using LanguageExt;
using MessagePack;

[assembly:MessagePackKnownType(typeof(HashMap<string, object>))]
[assembly:MessagePackKnownType(typeof(Arr<string>))]
[assembly:MessagePackKnownType(typeof(Option<string>))]
[assembly:MessagePackKnownType(typeof(Option<HashMap<string, object>>))]
[assembly:MessagePackKnownType(typeof(Option<DateTimeOffset>))]
