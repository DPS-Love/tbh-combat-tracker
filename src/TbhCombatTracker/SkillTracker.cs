using System;
using System.Collections.Generic;

namespace TbhCombatTracker
{
    /// <summary>按每次命中携带的技能键缓存显示名。弹道、范围技能和延迟命中可交错落地。</summary>
    internal static class SkillTracker
    {
        private static readonly Dictionary<string, SkillRef> NameCache =
            new Dictionary<string, SkillRef>(StringComparer.Ordinal);

        public static SkillRef For(string key, bool directMonsterAttack)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                if (!directMonsterAttack) return null;
                key = "MonsterActive";
            }

            lock (NameCache)
            {
                if (NameCache.TryGetValue(key, out var cached)) return cached;
                var name = key == "MonsterActive" ? Strings.MonsterAttack : Localize.TryGet(key);
                return NameCache[key] = new SkillRef
                {
                    Key = key,
                    Name = string.IsNullOrWhiteSpace(name) ? key : name,
                };
            }
        }
    }
}
