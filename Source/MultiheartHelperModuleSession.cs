using System;
using System.Collections.Generic;
using Celeste.Mod.MultiheartHelper.Data;
using Celeste.Mod.MultiheartHelper.UI;
using YamlDotNet.Serialization;

namespace Celeste.Mod.MultiheartHelper;

public class MultiheartHelperModuleSession : EverestModuleSession
{
    public List<string> collectedHearts = [];
    public List<Action> BeforeUpdateNextFrame = [];
    public List<string> collectedItems = [];
    public List<string> collectedLogs = [];

    public bool HasCateline = false;

    [YamlIgnore]
    public Queue<TerminalTab.TerminalLine> terminalLines = [];
}