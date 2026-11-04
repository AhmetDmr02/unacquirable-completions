using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UnacquirableCompletions
{
    internal static class JsonMerge
    {
        public static JObject TryParseObject(string json, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                JToken token = JToken.Parse(json);
                if (token is JObject obj) return obj;
                error = "must be a JSON object, e.g. {\"top_k\": 20}";
                return null;
            }
            catch (JsonReaderException ex)
            {
                error = ex.Message;
                return null;
            }
        }

        //null values delete the key so users can drop a field an adapter sends by default
        public static void Merge(JObject target, JObject source)
        {
            if (target == null || source == null) return;
            foreach (JProperty prop in source.Properties())
            {
                if (prop.Value.Type == JTokenType.Null)
                {
                    target.Remove(prop.Name);
                }
                else if (prop.Value is JObject sourceChild && target[prop.Name] is JObject targetChild)
                {
                    Merge(targetChild, sourceChild);
                }
                else
                {
                    target[prop.Name] = prop.Value.DeepClone();
                }
            }
        }
    }
}
