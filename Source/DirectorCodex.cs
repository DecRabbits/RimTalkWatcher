using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace RimTalkWatcher
{
    /// <summary>
    /// 导演词条库（三层知识架构的"解释层 + 查表层"）：
    ///   ① 事件触发登记 → ColonyKnowledge（X 死了 / Y 袭击过——发生才记，事件性知识）
    ///   ② 静态词条解释 → 本类 Glossary（衣衫褴褛是什么 / 特质怎么影响行为——
    ///      匹配到当前事件文本就自动注入 prompt，给 AI 的"概念解释层"，玩家零管理）
    ///   ③ 游戏查表候选 → FactionsLine / FactionCandidates / KeyPawnLines
    ///      （势力关系、关键小人性格——活表直读，网页台玩家挑着"记入常识"）
    /// 全部主线程调用；只走 RimWorld 公开集合，零反射。
    /// </summary>
    public static class DirectorCodex
    {
        private struct Entry
        {
            public readonly string[] Keys;
            public readonly string Text;
            public readonly string Cat;   // 知识类别（势力/性格/天气/工业/威胁/疾病…磁力贴 tag 用）
            public Entry(string cat, string keys, string text)
            {
                Cat = cat;
                Keys = keys.Split('|');
                Text = text;
            }
        }

        /* 静态词条内置默认（Data/Glossary.json 存在时整体覆盖，文件缺失/损坏回退这份 fail-safe）：
           覆盖导演系统真的会评论到的概念（警报标签 / 机制 / 高频特质）。
           keys 用 | 分隔，zh 标签子串 + 常见 en 词都放（双语玩家通吃）。
           ★ 数组序 = 匹配优先级（MatchDetailed 取前 2 命中）：具体词条必须排在泛词条之前，
             否则「染上了病（流感）」会先命中泛疾病条目的「流感」键，具体断言被遮蔽。
           第 33 轮录入 30 条机制断言（疾病 8/药物 8/天气事件 10/天气 4，源自 build_mech_kb.py
           的 XML 数值推导，src 溯源见 Tools/mech_kb_preview.json）；旧泛词条键同步修剪
           （疾病删流感/瘟疫、高温删热浪、天气删大雪、情绪删裸「精神」、灵能删「心灵」）。 */
        private static readonly Entry[] BuiltInGlossary = new Entry[]
        {
            new Entry("疾病", "狂暴症感染|scaria", "狂暴症感染：不会直接致死，但放任恶化会引发别的严重后果；包扎一次约维持 12 小时，需按时复诊；安置病床、指定医生、优先用更好的药。"),
            new Entry("疾病", "流感|flu", "流感：完全不管约 4.0 天就恶化到致死，而免疫要 4.2 天才建立——只差一点，及时治疗就能翻盘；包扎一次约维持 12 小时，需按时复诊；安置病床、指定医生、优先用更好的药。"),
            new Entry("疾病", "动物流感", "动物流感：免疫约 3.8 天建立，早于致死线，身体底子好时不打针也能扛过；包扎一次约维持 48 小时，需按时复诊；安置病床、指定医生、优先用更好的药。"),
            new Entry("疾病", "瘟疫|plague", "瘟疫：完全不管约 1.5 天就恶化到致死，而免疫要 1.9 天才建立——差距明显，必须立刻治疗；包扎一次约维持 12 小时，需按时复诊；安置病床、指定医生、优先用更好的药。"),
            new Entry("疾病", "动物瘟疫", "动物瘟疫：完全不管约 1.5 天就恶化到致死，而免疫要 1.6 天才建立——只差一点，及时治疗就能翻盘；包扎一次约维持 48 小时，需按时复诊；安置病床、指定医生、优先用更好的药。"),
            new Entry("疾病", "疟疾|malaria", "疟疾：完全不管约 2.7 天就恶化到致死，而免疫要 3.2 天才建立——余量不多，要尽早治疗；包扎一次约维持 12 小时，需按时复诊；安置病床、指定医生、优先用更好的药。"),
            new Entry("疾病", "昏睡病|sleeping sickness", "昏睡病：完全不管约 8.3 天就恶化到致死，而免疫要 10.0 天才建立——余量不多，要尽早治疗；包扎一次约维持 32 小时，需按时复诊；安置病床、指定医生、优先用更好的药。"),
            new Entry("疾病", "感染|wound infection|infection", "感染：完全不管约 1.2 天就恶化到致死，而免疫要 1.6 天才建立——差距明显，必须立刻治疗；包扎一次约维持 12 小时，需按时复诊；安置病床、指定医生、优先用更好的药。"),
            new Entry("药物", "酒精成瘾|alcohol addiction", "酒精成瘾：断药后戒断反应会拖垮工作能力和心情，但坚持戒断约 30 天可彻底解除成瘾；期间要么继续供给成瘾品，要么关起来熬过去。"),
            new Entry("药物", "仙馐果成瘾|ambrosia addiction", "仙馐果成瘾：断药后戒断反应会拖垮工作能力和心情，但坚持戒断约 10 天可彻底解除成瘾；期间要么继续供给成瘾品，要么关起来熬过去。"),
            new Entry("药物", "活力水成瘾|go-juice addiction", "活力水成瘾：断药后戒断反应会拖垮工作能力和心情，但坚持戒断约 22 天可彻底解除成瘾；期间要么继续供给成瘾品，要么关起来熬过去。"),
            new Entry("药物", "魔鬼素渴求|luciferium", "魔鬼素渴求：不可戒除——必须持续供给，断药后机械粒子失稳会导致精神崩溃并死亡，绝不能断供。"),
            new Entry("药物", "佩诺西林|penoxycyline", "佩诺西林：只预防、不治疗——能阻断疟疾、昏睡病、瘟疫的新感染，一次服用可维持约 6 天，建议每 5 天补服。已经感染的病人（包括尚未发病的潜伏期）服用了无效，只能靠医药治疗。"),
            new Entry("药物", "精神叶制品成瘾|psychite addiction", "精神叶制品成瘾：断药后戒断反应会拖垮工作能力和心情，但坚持戒断约 30 天可彻底解除成瘾；期间要么继续供给成瘾品，要么关起来熬过去。"),
            new Entry("药物", "大麻成瘾|smokeleaf addiction", "大麻成瘾：断药后戒断反应会拖垮工作能力和心情，但坚持戒断约 30 天可彻底解除成瘾；期间要么继续供给成瘾品，要么关起来熬过去。"),
            new Entry("药物", "清醒丸成瘾|wake-up addiction", "清醒丸成瘾：断药后戒断反应会拖垮工作能力和心情，但坚持戒断约 22 天可彻底解除成瘾；期间要么继续供给成瘾品，要么关起来熬过去。"),
            new Entry("机制", "太阳耀斑|solar flare", "太阳耀斑：所有电器停摆——冷藏失效食物会腐坏、电动炮塔和电灯都不能用。"),
            new Entry("机制", "日蚀|日食|eclipse", "日蚀：白天也一片昏暗，太阳能板停发电、户外工作视野受限。"),
            new Entry("机制", "心灵低语|psychic drone", "心灵低语：只压制某一种性别的所有人，持续几天心情大幅恶化，重度时可能诱发精神崩溃——给受影响的人安排娱乐和休息。"),
            new Entry("机制", "心灵抚慰波|psychic soothe", "心灵抚慰波：只作用于某一种性别，让这些人心情持续变好，是难得的缓冲期。"),
            new Entry("机制", "有毒尘埃|毒雾|toxic fallout", "有毒尘埃：任何不在屋顶下的人类和动物都会慢慢中毒，物品则会因受到腐蚀而加速老化。"),
            new Entry("机制", "火山冬天|volcanic winter", "火山冬天：气温下降，植物生长速度减缓。"),
            new Entry("机制", "热浪|heat wave", "热浪：你可以用蒸发制冷器或者空调保持室内凉爽，或者去到大山深处避暑。"),
            new Entry("机制", "寒流|cold snap", "寒流：请确保拥有温度适宜的庇护所以及合身的保暖衣物，如果可能的话，尽量在作物被冻死前抢收产物。"),
            new Entry("机制", "歼星武器|planetkiller", "歼星武器：命中即全灭，无法防御——只能在此之前造飞船逃离或做完想做的事。"),
            new Entry("机制", "极光|aurora", "极光：一片美丽的极光照亮了天空，起伏的色彩会让在外面看到的人心情愉悦。"),
            new Entry("天气", "暴风雨|rainy thunderstorm", "暴风雨：远程命中率降到平时的 80%，对枪战和狩猎都不利。"),
            new Entry("天气", "雾雨|foggy rain", "雾雨：远程命中率降到平时的 50%，对枪战和狩猎都不利。"),
            new Entry("天气", "大雪|heavy snow", "大雪：远程命中率降到平时的 80%，对枪战和狩猎都不利；持续积雪会拖慢移动，注意清路与保暖。"),
            new Entry("天气", "小雪|gentle snow", "小雪：远程命中率降到平时的 80%，对枪战和狩猎都不利；持续积雪会拖慢移动，注意清路与保暖。"),
            new Entry("衣着", "衣衫褴褛|tattered|破洞的衣", "衣衫褴褛：有人穿着破损的衣物，心情会下降——做几件新衣服就能解决。"),
            new Entry("生存", "食物不足|挨饿|饥饿|starvation|hungry", "食物不足：粮仓见底，赶紧做饭、打猎或贸易补上，否则会有人饿死。"),
            new Entry("情绪", "情绪崩溃|精神崩溃|崩溃边缘|mental break", "情绪崩溃：心情太差会精神崩溃（暴食、狂走甚至伤人）——越是缺人越要哄。"),
            new Entry("生存", "低温|寒冷|失温|hypotherm|冻僵|御寒", "低温：气温过低会失温冻伤，没有暖气和厚衣是会死人的。"),
            new Entry("生存", "高温|中暑|heat stroke|酷热", "高温：气温过高会中暑，正午别让小人穿着厚衣在外面赶工。"),
            new Entry("生存", "睡眠不足|疲惫|困倦|tired|缺觉", "睡眠不足：长期不睡会精神恍惚直至崩溃，给他们一张床和一个喘息的时机。"),
            new Entry("疾病", "麻疹|疾病|disease", "疾病：传染病需要卧床静养和高护理，拖久了会有并发症。"),
            new Entry("威胁", "野兽|捕食|animal attack|predator", "野兽袭击：捕食动物盯上了殖民地——关好门，或者派人解决它。"),
            new Entry("机制", "闪电风暴|lightning storm|雷暴", "闪电风暴：雷击可能引燃火灾，好在暴雨也会把它浇灭。"),
            new Entry("机制", "精神休克|psychic shock|精神波", "精神休克：无形的精神波把人击晕——倒下的人需要抬回去静养。"),
            new Entry("威胁", "袭击|突袭|raid|attack|入侵", "袭击：敌对派系来犯，目标是杀人或掳走物资——武装小人和防御工事是底气。"),
            new Entry("社交", "商队|贸易|trade|caravan", "商队：过路商队可以买卖物资，趁热把多余的东西换成稀缺品。"),
            new Entry("社交", "访客|旅客|visitor|guest|做客", "访客：中立派系来做客——招待好了加好感，怠慢了掉关系。"),
            new Entry("社交", "囚犯|俘虏|prisoner|capture", "囚犯：俘虏可以招募、释放或处决——招募需要时间，牢房要关好别让人跑了。"),
            new Entry("社交", "招募|recruit|新人|入伙", "招募：新人是双刃剑——多一双手，也多一张嘴。"),
            new Entry("事件", "婚礼|wedding|成婚", "婚礼：办一场婚礼能提升全殖民地的心情。"),
            new Entry("事件", "葬礼|下葬|funeral|grave", "葬礼：安葬逝者能安抚生者——没有坟墓会让人心神不宁。"),
            new Entry("事件", "派对|party|聚会", "派对：一场派对能拉高不少心情，尤其在人手短缺的日子。"),
            new Entry("威胁", "机械体|机械族|mechanoid|机械蜈蚣", "机械体：远古机械大军——普通武器打不穿装甲，需要 EMP 和穿甲武器。"),
            new Entry("天气", "暴雨|下雨|降雨|大雨|暴雪|降雪|寒潮|干旱|沙尘暴|酷热", "天气：极端天气会拖慢户外工作、拉低心情甚至引发生病——小人们会自己回屋里躲，不需要谁去指挥。"),
            new Entry("事件", "求救|残骸|坠毁|太空船|逃亡舱|飞船", "事件信件：天降的意外与机遇——查清来历再决定接不接，殖民地的历史常被这些转机改写。"),
            new Entry("建造", "蓝图|建造|施工|规划", "建造：屏幕外的玩家用界面摆放蓝图，殖民地里的小人搬运材料照图施工。蓝图放不了不合法的位置——但报错只在界面上，小人们看不见也不在乎。"),
            new Entry("工业", "需要维修|待修|修理|维修|损坏", "维修：设备或机械体损坏待修——修不好就一直瘫痪，安排人手优先处理。"),
            new Entry("研究", "研究|科研|research|项目", "研究：解锁新科技的过程——没有进行中的项目就选一个，产出是长期回报。"),
            new Entry("工业", "钻探|油井|石化|裂解|泵站", "工业设施：油井、裂解设备一类的基础工业——资源链的上游，坏一下就断供。"),
            new Entry("机制", "虫肉|insect meat", "虫肉：昆虫尸体上割的肉，灰糊糊黏腻难吃——生吃掉心情 -6，做成料理 -3（各 1 天）；只有「凿穴者」信条的信徒当美食（+6）。正常没人主动吃，留作应急储备或做料理压味。"),
            new Entry("威胁", "虫灾|虫巢|insect|虫子", "虫灾：虫巢在黑暗里扩散——挖矿时别惊动它们，火和近战是对头。"),
            new Entry("机制", "灵能|psycast", "灵能：神经增敏者可以释放灵能——无形的力量，用对了能扭转战局。"),
            new Entry("人格", "工作狂|workaholic", "工作狂：闲不下来，不干活会浑身难受——天生的劳碌命。"),
            new Entry("人格", "夜猫子|夜行|night owl", "夜猫子：晚上精神白天困——排班时让他值夜班刚刚好。"),
            new Entry("人格", "乐天|乐观|sanguine|optimist", "乐天派：天生心情好，是殖民地的定海神针。"),
            new Entry("人格", "悲观|pessimist|抑郁", "悲观主义者：看什么都丧，心情底子低——多留意他。"),
            new Entry("人格", "暴食|gourmand|大胃", "暴食：吃得比别人多一份——算食物储备时记得算他一份。"),
            new Entry("人格", "易怒|神经|irritable|volatile", "易怒：容易和人吵架——社交摩擦的火药桶，别让他俩排一班。"),
            new Entry("人格", "美丽|beauty|好看", "美丽：天生好看，社交有优势。"),
            new Entry("人格", "丑陋|ugly|难看", "丑陋：长相不讨喜，社交容易碰壁——别派他去谈判。"),
            new Entry("人格", "血气|bloodlust|嗜血", "血气之勇：看到暴力会兴奋——战斗结束后别人做噩梦，他反而高兴。"),
            new Entry("人格", "慢速|slowpoke|慢步", "慢速步态：走路比别人慢半拍——别让他做赶时间的活。"),
            new Entry("人格", "快速步态|jogger|健步", "快速步态：天生的飞毛腿——跑腿和搬运的好手。"),
            new Entry("势力", "敌对|hostile", "敌对派系：关系势不两立——会派袭击队和掳掠队，别指望谈判。"),
            new Entry("势力", "盟友|ally|友好", "盟友：关系友好——请求援助会派兵支援，但人情是要还的。"),
        };

        private static Entry[] _glossary = BuiltInGlossary;

        // 词条库来源标记（true=外置 Data/Glossary.json 生效；false=内置 fail-safe）——网页台展示用。
        private static bool _glossaryExternal;
        // 全库 JSON 缓存：词条只在 LoadGlossary（mod 构造，主线程，服务器启动之前）时变，
        // 之后只读。IO 线程按需取用；懒构建是幂等的，并发首取最坏各算一份同值结果，无副作用。
        private static volatile string _glossaryJson;

        // 内部事件类型名的展示级英译内置默认（Data/Glossary.json 的 eventTypeEn 段可覆盖/扩展；
        // 仅进 prompt 展示，不影响 EventMemory/TopicHeat 内部键。固定内部名共 6 条——
        // 动态事件标题走 RimWorld 本地化，英文玩家下本来就是英文，无需翻译）。
        private static readonly Dictionary<string, string> BuiltInEventTypeEn =
            new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "救援行动", "rescue operation" },
            { "救治", "medical treatment" },
            { "感染", "infection" },
            { "内部警报", "internal alert" },
            { "决策", "a decision to make" },
            { "玩家选择", "the player's choice" },
            { "导演插话", "director's interjection" }
        };

        private static Dictionary<string, string> _eventTypeEn = BuiltInEventTypeEn;

        // ═══ 外置词条库（Data/Glossary.json；RimTalkWatcherMod 构造时调用）═══

        /// <summary>
        /// 加载外置词条库（mod 根目录 Data/Glossary.json）。解析失败/文件缺失 → 保留内置默认
        /// （fail-safe）；日志记结果。改文件重启游戏生效。
        /// </summary>
        public static void LoadGlossary(string modRootDir)
        {
            try
            {
                string path = System.IO.Path.Combine(modRootDir ?? "", "Data", "Glossary.json");
                if (!System.IO.File.Exists(path))
                {
                    Log.Message("[RimTalkWatcher] 词条库文件不存在（用内置默认）：" + path);
                    return;
                }
                string json = System.IO.File.ReadAllText(path);
                Entry[] g = ParseEntries(json, "entries");
                Dictionary<string, string> et = ParsePairs(json, "eventTypeEn");
                if (g != null && g.Length > 0) { _glossary = g; _glossaryExternal = true; _glossaryJson = null; }
                if (et != null && et.Count > 0) _eventTypeEn = et;
                Log.Message("[RimTalkWatcher] 词条库已加载：词条 " + _glossary.Length
                    + " 条 / 事件译名 " + _eventTypeEn.Count + " 条（Data/Glossary.json）");
            }
            catch (Exception ex)
            {
                Log.Warning("[RimTalkWatcher] 词条库加载失败（用内置默认）：" + ex.Message);
            }
        }

        /// <summary>内部事件类型名的展示级英译（查外置表，未收录原样返回）。</summary>
        public static string TranslateEventType(string type)
        {
            if (string.IsNullOrEmpty(type)) return type;
            string en;
            return _eventTypeEn.TryGetValue(type, out en) ? en : type;
        }

        /// <summary>定位 "key" 后的 [ ... ] 区间（跳过字符串字面量，防文本里的括号截断）。</summary>
        private static string ExtractArrayRegion(string json, string key)
        {
            int k = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (k < 0) return null;
            int colon = json.IndexOf(':', k + key.Length + 2);
            if (colon < 0) return null;
            // ★ 从冒号**之后**开始跳空白：colon 本身指着 ':'（非空白），
            //   从 colon 起跳会原地不动 → 下面 json[colon] != '[' 恒真 → 整库解析返回 null。
            //   后果：外置 Data/Glossary.json 从来没被真正加载过，一直静默走内置 fail-safe
            //   （两库内容一致所以匹配看不出差别，只有 ext 标记/条数变化才暴露）。第 34 轮修复。
            int start = colon + 1;
            while (start < json.Length && char.IsWhiteSpace(json[start])) start++;
            if (start >= json.Length || json[start] != '[') return null;
            int depth = 0;
            for (int i = start; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '"')
                {
                    i++;
                    while (i < json.Length && json[i] != '"')
                    {
                        if (json[i] == '\\') i++;
                        i++;
                    }
                }
                else if (c == '[') depth++;
                else if (c == ']')
                {
                    depth--;
                    if (depth == 0) return json.Substring(start, i - start + 1);
                }
            }
            return null;
        }

        private static Entry[] ParseEntries(string json, string key)
        {
            string region = ExtractArrayRegion(json, key);
            if (region == null) return null;
            List<string> objs = JsonUtil.SplitObjects(region);
            var result = new List<Entry>(objs.Count);
            for (int i = 0; i < objs.Count; i++)
            {
                string cat = JsonUtil.ExtractString(objs[i], "cat");
                string keys = JsonUtil.ExtractString(objs[i], "keys");
                string text = JsonUtil.ExtractString(objs[i], "text");
                if (string.IsNullOrEmpty(keys) || string.IsNullOrEmpty(text)) continue; // 残缺条目跳过，不炸整库
                result.Add(new Entry(string.IsNullOrEmpty(cat) ? "其他" : cat, keys, text));
            }
            return result.ToArray();
        }

        private static Dictionary<string, string> ParsePairs(string json, string key)
        {
            string region = ExtractArrayRegion(json, key);
            if (region == null) return null;
            List<string> objs = JsonUtil.SplitObjects(region);
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < objs.Count; i++)
            {
                string zh = JsonUtil.ExtractString(objs[i], "zh");
                string en = JsonUtil.ExtractString(objs[i], "en");
                if (!string.IsNullOrEmpty(zh) && !string.IsNullOrEmpty(en)) result[zh] = en;
            }
            return result;
        }
        /// <summary>按解释原文定位词条（结构体可空返回；CategoryByText/TitleByText 共用）。</summary>
        private static Entry? EntryByExplanation(string explanationText)
        {
            if (string.IsNullOrEmpty(explanationText)) return null;
            string t = explanationText.Trim().TrimEnd('。', '.');
            for (int i = 0; i < _glossary.Length; i++)
                if (_glossary[i].Text.TrimEnd('。', '.') == t) return _glossary[i];
            return null;
        }

        /// <summary>按解释原文反查词条类别（网页归档时自动打类别标签）。</summary>
        public static string CategoryByText(string explanationText)
        {
            Entry? e = EntryByExplanation(explanationText);
            return e.HasValue ? e.Value.Cat : null;
        }

        /// <summary>按解释原文反查词条关键词（低温：气温过低… → 低温；网页归档时做标题用）。</summary>
        public static string TitleByText(string explanationText)
        {
            Entry? e = EntryByExplanation(explanationText);
            if (!e.HasValue) return null;
            int colon = e.Value.Text.IndexOf('：');
            return colon > 0 ? e.Value.Text.Substring(0, colon) : null;
        }

        /// <summary>匹配当前事件文本，返回 [触发词, 解释原文] 对（交接页翻译式高亮用）。</summary>
        public static List<KeyValuePair<string, string>> MatchDetailed(string text)
        {
            var hits = new List<KeyValuePair<string, string>>();
            if (string.IsNullOrEmpty(text)) return hits;
            string low = text.ToLowerInvariant();
            for (int i = 0; i < _glossary.Length && hits.Count < 2; i++)
            {
                var keys = _glossary[i].Keys;
                for (int k = 0; k < keys.Length; k++)
                {
                    if (string.IsNullOrEmpty(keys[k])) continue;
                    if (low.Contains(keys[k].ToLowerInvariant()) || text.Contains(keys[k]))
                    {
                        hits.Add(new KeyValuePair<string, string>(keys[k], _glossary[i].Text));
                        break;
                    }
                }
            }
            return hits;
        }

        /// <summary>匹配当前事件文本，返回最多 2 条词条解释原文（交接记录按钮候选）。</summary>
        public static List<string> MatchList(string text)
        {
            var result = new List<string>();
            foreach (KeyValuePair<string, string> p in MatchDetailed(text)) result.Add(p.Value);
            return result;
        }

        /// <summary>匹配当前事件文本，返回最多 2 条词条解释（带前缀的 prompt 块）。无命中返回 null。</summary>
        public static string MatchBlock(string text)
        {
            List<string> hits = MatchList(text);
            if (hits.Count == 0) return null;
            var lines = new List<string>();
            for (int i = 0; i < hits.Count; i++) lines.Add("· " + hits[i]);
            return "词条背景（帮你解释机制，不要照念）：\n" + string.Join("\n", lines.ToArray());
        }

        /// <summary>
        /// 首个命中词条的**正文**（不加前缀）：给思考流逐条标注「词条」用——
        /// 玩家点解读时可直接以词条解释为底稿改写记入。带缓存（同一文本重复查表零开销）。
        /// </summary>
        public static string MatchFirst(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string hit;
            if (_firstCache.TryGetValue(text, out hit)) return hit;
            hit = null;
            string low = text.ToLowerInvariant();
            for (int i = 0; i < _glossary.Length && hit == null; i++)
            {
                var keys = _glossary[i].Keys;
                for (int k = 0; k < keys.Length; k++)
                {
                    if (string.IsNullOrEmpty(keys[k])) continue;
                    if (low.Contains(keys[k].ToLowerInvariant()) || text.Contains(keys[k]))
                    {
                        hit = _glossary[i].Text;
                        break;
                    }
                }
            }
            if (_firstCache.Count > 256) _firstCache.Clear(); // 环形防膨胀
            _firstCache[text] = hit;
            return hit;
        }

        private static readonly Dictionary<string, string> _firstCache =
            new Dictionary<string, string>(64);

        // ═══ 预制词条全库导出（网页台 KN.03 只读浏览区；GET /api/glossary）═══

        /// <summary>
        /// 全库 JSON：{"n":条数,"ext":是否外置库,"e":[{i,cat,ti,keys,text}…]}。
        /// 数组序原样保留（= 匹配优先级，前 2 命中），i 为 0 基序号，网页可显示「优先级」。
        /// 走独立端点而非主快照：70 条 ×~60 字会撑爆 1.5s 轮询的 10~30KB 预算，
        /// 且词条随 mod 版本固定、无需每帧重发（同 /api/handoff 的按需拉取范式）。
        /// 纯只读拼装，无游戏状态依赖——IO 线程可直接调。
        /// </summary>
        public static string GlossaryToJson()
        {
            string cached = _glossaryJson;
            if (cached != null) return cached;
            Entry[] g = _glossary;
            var sb = new System.Text.StringBuilder(8192);
            sb.Append("{\"n\":").Append(g.Length)
              .Append(",\"ext\":").Append(_glossaryExternal ? "true" : "false")
              .Append(",\"e\":[");
            for (int i = 0; i < g.Length; i++)
            {
                if (i > 0) sb.Append(',');
                // 标题 = 正文冒号前缀（流感：… → 流感）；无冒号则空串，前端回落首个关键词
                string text = g[i].Text ?? "";
                int colon = text.IndexOf('：');
                string title = colon > 0 ? text.Substring(0, colon) : "";
                sb.Append("{\"i\":").Append(i)
                  .Append(",\"cat\":\"").Append(JsonUtil.Escape(g[i].Cat)).Append('"')
                  .Append(",\"ti\":\"").Append(JsonUtil.Escape(title)).Append('"')
                  .Append(",\"keys\":[");
                string[] keys = g[i].Keys;
                for (int k = 0; k < keys.Length; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.Append('"').Append(JsonUtil.Escape(keys[k])).Append('"');
                }
                sb.Append("],\"text\":\"").Append(JsonUtil.Escape(text)).Append("\"}");
            }
            sb.Append("]}");
            string json = sb.ToString();
            _glossaryJson = json;
            return json;
        }

        /// <summary>势力关系一行（查活表）：「势力：敌对 X、Y｜盟友 Z」。无相关派系返回 null。</summary>
        public static string FactionsLine()
        {
            Faction player = Faction.OfPlayer;
            if (player == null || Find.FactionManager == null) return null;
            var hostile = new List<string>();
            var ally = new List<string>();
            foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
            {
                if (f == player || f.temporary) continue;
                if (f.HostileTo(player))
                {
                    if (hostile.Count < 2) hostile.Add(f.Name);
                }
                else if (f.PlayerRelationKind == FactionRelationKind.Ally)
                {
                    if (ally.Count < 1) ally.Add(f.Name);
                }
            }
            if (hostile.Count == 0 && ally.Count == 0) return null;
            string s = "势力（背景参考）：";
            if (hostile.Count > 0) s += "敌对 " + string.Join("、", hostile.ToArray());
            if (ally.Count > 0) s += (hostile.Count > 0 ? "｜" : "") + "盟友 " + string.Join("、", ally.ToArray());
            return s;
        }

        /// <summary>小人性格列表（无前缀："速学者、沉鱼落雁"；prompt 处自加前缀，网页卡用 tag 表达类别）。</summary>
        public static string PawnTraitsLine(Pawn pawn)
        {
            if (pawn == null || pawn.story == null || pawn.story.traits == null) return null;
            try
            {
                var all = pawn.story.traits.allTraits;
                if (all == null || all.Count == 0) return null;
                var labels = new List<string>();
                for (int i = 0; i < all.Count && labels.Count < 3; i++)
                {
                    if (all[i] == null || all[i].LabelCap == null) continue;
                    labels.Add(all[i].LabelCap.ToString());
                }
                if (labels.Count == 0) return null;
                return string.Join("、", labels.ToArray());
            }
            catch { return null; }
        }
    }
}

