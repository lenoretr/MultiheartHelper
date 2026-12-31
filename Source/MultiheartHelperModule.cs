using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Celeste.Mod.Meta;
using Celeste.Mod.MultiheartHelper.Data;
using Celeste.Mod.MultiheartHelper.Entities;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using Monocle;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;

namespace Celeste.Mod.MultiheartHelper;

public class MultiheartHelperModule : EverestModule {
    public static MultiheartHelperModule Instance { get; private set; }

    public override Type SettingsType => typeof(MultiheartHelperModuleSettings);
    public static MultiheartHelperModuleSettings Settings => (MultiheartHelperModuleSettings) Instance._Settings;

    public override Type SessionType => typeof(MultiheartHelperModuleSession);
    public static MultiheartHelperModuleSession Session => (MultiheartHelperModuleSession) Instance._Session;

    public override Type SaveDataType => typeof(MultiheartHelperModuleSaveData);
    public static MultiheartHelperModuleSaveData SaveData => (MultiheartHelperModuleSaveData) Instance._SaveData;

    public static Dictionary<string, MultiheartMetadata> multiheartData = [];
    public static Dictionary<string, AreaItemMetadata> itemData = [];
    private static Dictionary<int, MultiheartHelperModuleSaveData> mhhSelect = [];
    private static List<ILHook> hooks = new();

    public MultiheartHelperModule()
    {
        Instance = this;
#if DEBUG
        // debug builds use verbose logging
        Logger.SetLogLevel(nameof(MultiheartHelperModule), LogLevel.Verbose);
#else
        // release builds use info logging to reduce spam in log files
        Logger.SetLogLevel(nameof(MultiheartHelperModule), LogLevel.Info);
#endif
    }

    public override void Load()
    {
        On.Celeste.AreaData.Load += PostAreaLoad;
        IL.Celeste.OuiJournalProgress.ctor += Hook_OuiJournalProgress_ctor;
        On.Monocle.Scene.BeforeUpdate += Hook_BeforeUpdate;
        On.Celeste.LevelExit.Begin += PreExitBegin;
        IL.Celeste.OuiJournalPoem.PoemLine.Render += Hook_CorrectPoemRender;
        On.Celeste.OuiFileSelectSlot.OnContinueSelected += Hook_ResetMSDCache;
        On.Celeste.OuiChapterPanel.UpdateStats += ReskinHeart;
        hooks.Add(new ILHook(typeof(OuiFileSelectSlot).GetMethod("orig_Render"), Hook_SaveSlotRender));
        MultiheartModifier.Hook();
        SemipermanentCrumbleBlock.Hook();
        LineMirror.Hook();
        SpinnerBreakController.Load();
        CatelineRefill.Load();
    }

    public override void Unload()
    {
        On.Celeste.AreaData.Load -= PostAreaLoad;
        IL.Celeste.OuiJournalProgress.ctor -= Hook_OuiJournalProgress_ctor;
        On.Monocle.Scene.BeforeUpdate -= Hook_BeforeUpdate;
        On.Celeste.LevelExit.Begin -= PreExitBegin;
        IL.Celeste.OuiJournalPoem.PoemLine.Render -= Hook_CorrectPoemRender;
        On.Celeste.OuiFileSelectSlot.OnContinueSelected -= Hook_ResetMSDCache;
        On.Celeste.OuiChapterPanel.UpdateStats -= ReskinHeart;
        foreach(ILHook hook in hooks)
            hook.Dispose();
        IL.Celeste.OuiFileSelectSlot.Render -= Hook_SaveSlotRender;
        MultiheartModifier.Unhook();
        SemipermanentCrumbleBlock.Unhook();
        LineMirror.Unhook();
        SpinnerBreakController.Unload();
        CatelineRefill.Unload();
    }
    
    private void ReskinHeart(On.Celeste.OuiChapterPanel.orig_UpdateStats orig, OuiChapterPanel self, bool wiggle, bool? overrideStrawberryWiggle, bool? overrideDeathWiggle, bool? overrideHeartWiggle)
    {
        if(multiheartData.TryGetValue(self.Area.SID, out var multiheart) && SaveData.TryGetData(self.Area.ID, out var saved))
        {
            HeartInfo last = multiheart.Hearts.LastOrDefault(h => saved.unlockedHearts.Contains(h.Name));
            if(last != null && last.CardSprite != null)
            {
                Sprite heart = new Sprite(GFX.Gui, last.CardSprite);
                heart.CenterOrigin();
                heart.Justify = new Vector2(0.5f, 0.5f);
                heart.AddLoop("idle", "spin", 0, 0);
                heart.AddLoop("spin", "spin", 0.08f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10);
                heart.Play("spin");
                heart.Position = new Vector2(1920, 1080) * 0.5f;
                heart.Color = Color.White;
                self.heart.Sprites[0] = heart;
            }
            else
            {
                Sprite heart = self.heart.Sprites[0] = GFX.GuiSpriteBank.Create("heartgem0");
                heart.Visible = false;
                heart.Play("spin");
            }
        }
        else
        {
            Sprite heart = self.heart.Sprites[0] = GFX.GuiSpriteBank.Create("heartgem0");
            heart.Visible = false;
            heart.Play("spin");
        }
        orig(self, wiggle, overrideStrawberryWiggle, overrideDeathWiggle, overrideHeartWiggle);
    }

    private void Hook_ResetMSDCache(On.Celeste.OuiFileSelectSlot.orig_OnContinueSelected orig, OuiFileSelectSlot self)
    {
        orig(self);
        mhhSelect.Clear();
    }

    private void Hook_SaveSlotRender(ILContext il)
    {
        ILCursor c = new ILCursor(il);
        c.GotoNext(MoveType.Before, instr => instr.MatchLdstr("heartgem"));
        //IL_028f: brfalse.s    IL_02ce
        c.GotoPrev(MoveType.Before, instr => instr.MatchBrfalse(out _));
        c.EmitLdarg0();
        c.EmitLdloc(17);
        c.EmitLdloc(16);
        c.EmitLdloc(14);
        c.EmitDelegate(ShouldRenderVanilla);
    }

    private static bool ShouldRenderVanilla(bool orig, OuiFileSelectSlot self, int pseudoSide, int heartIndex, Vector2 position) {
        if (heartIndex >= self.SaveData.LevelSetStats.Areas.Count) return orig;
        string area = self.SaveData.LevelSetStats.Areas[heartIndex]?.SID;

        if(!multiheartData.TryGetValue(area, out var multiheart))
            return orig;

        if(!mhhSelect.TryGetValue(self.SaveData.FileSlot, out var msd)) {
            string path = Path.Join(UserIO.SavePath, $"{self.SaveData.FileSlot}-modsave-MultiheartHelper.celeste");
            if(!File.Exists(path))
                return orig;
            using StreamReader reader = File.OpenText(path);
            mhhSelect[self.SaveData.FileSlot] = msd = YamlHelper.Deserializer.Deserialize<MultiheartHelperModuleSaveData>(reader);
        }
        if(msd.TryGetData(AreaData.Get(area).ID, out var data)) {
            var toRender = multiheart.Hearts.FindAll(heart => data.unlockedHearts.Contains(heart.Name));
            var startPos = new Vector2(-(toRender.Count-1)/2f, (toRender.Count-1)/2f);
            foreach (var heart in toRender) {
                MTN.FileSelect[heart.Texture].DrawCentered(position + new Vector2(0.0f, pseudoSide * 14) + startPos * multiheart.Spacing * 0.2f);
                startPos += new Vector2(1, -1);
            }
            // var heart = multiheart.Hearts.LastOrDefault(h => data.unlockedHearts.Contains(h.Name));

            return false;
        }

        return orig;
    }

    private void Hook_CorrectPoemRender(ILContext il)
    {
        FieldInfo text = typeof(OuiJournalPoem).GetNestedType("PoemLine", BindingFlags.NonPublic).GetField("Text");
        ILCursor c = new ILCursor(il);
        c.GotoNext(MoveType.After, i => i.MatchCallvirt<Atlas>("get_Item"));
        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Ldfld, text); 
        c.EmitDelegate(CorrectTexture);
        
        c.GotoNext(MoveType.After, i => i.MatchLdfld(text));
        c.EmitDelegate(CorrectPoem);
    }

    private static string CorrectPoem(string poem)
    {
        if(!poem.EndsWith("_@@}"))
            return poem;
        
        try {
            string baseID = poem.Split("_@@@@_")[0]["<INVALID> {".Length..];
            string heartID = poem.Split("_@@@@_")[^1][..^4];
            string sid = heartID.Split("_@@_")[0];
            string heart = heartID.Split("_@@_")[1];

            return Dialog.Clean($"{baseID}_{heart}");
        }
        catch(IndexOutOfRangeException)
        {
            return poem;
        }
    }

    private static MTexture CorrectTexture(MTexture orig, string poem)
    {
        if(!poem.EndsWith("_@@}"))
            return orig;

        try {
            string baseID = poem.Split("_@@@@_")[0]["<INVALID> {".Length..];
            string heartID = poem.Split("_@@@@_")[^1][..^4];
            string sid = heartID.Split("_@@_")[0];
            string heart = heartID.Split("_@@_")[1];

            if(multiheartData.TryGetValue(sid, out var multiheart))
            {
                return MTN.Journal[multiheart.Hearts.FirstOrDefault(h => h.Name.ToLower() == heart)?.Texture ?? orig.AtlasPath];
            }
            return orig;
        }
        catch(IndexOutOfRangeException)
        {
            return orig;
        }
    
    }

    private void PreExitBegin(On.Celeste.LevelExit.orig_Begin orig, LevelExit self)
    {
        AreaData data = AreaData.Get(self.session);
        MapMetaCompleteScreen old = data.Meta.CompleteScreen;
        if(Session.collectedHearts.Count > 0 && multiheartData.TryGetValue(data.SID, out var multiheart))
        {
            MapMetaCompleteScreen screen = multiheart.Hearts.FirstOrDefault(h => h.Name == Session.collectedHearts[^1])?.CompleteScreen;
            if(screen != null)
            {
                Logger.Info("MHHLenore", $"Changing endscreen to {screen.Atlas} {string.Join(' ', Session.collectedHearts)}!!!!!");
                data.Meta.CompleteScreen = screen;
            }
        }
        
        orig(self);
        data.Meta.CompleteScreen = old;
    }

    // private static void Hook_LevelExitBegin(ILContext il)
    // {
    //     FieldInfo completeMeta = typeof(LevelExit).GetField("completeMeta", BindingFlags.NonPublic | BindingFlags.Instance);
    //     ILCursor c = new ILCursor(il);
    //     Logger.Info("MHHLenore", typeof(RunThread).GetMethod("Start", BindingFlags.Static | BindingFlags.Public).ToString());
    //     c.GotoNext(MoveType.After, i => i.MatchLdcI4(0));
    //     c.Index++;
    //     c.EmitLdarg0();
    //     c.EmitLdarg0();
    //     c.EmitLdarg0();
    //     c.EmitLdfld(completeMeta);
    //     c.EmitDelegate(CorrectEndscreen);
    //     c.EmitStfld(completeMeta);
    // }

    private void Hook_BeforeUpdate(On.Monocle.Scene.orig_BeforeUpdate orig, Monocle.Scene self)
    {
        if (Session != null)
        {
            foreach (var action in Session.BeforeUpdateNextFrame)
            {
                action?.Invoke();
            }
            Session.BeforeUpdateNextFrame.Clear();
        }
        orig(self);
    }

    private static void Hook_OuiJournalProgress_ctor(ILContext il)
    {
        ILCursor c = new(il);
        c.GotoNext(i => i.MatchLdstr("heartgem"));
        c.GotoNext(i => i.MatchLdstr("dot"));
        c.Index -= 2;
        c.Emit(OpCodes.Ldloc_2);
        c.Emit(OpCodes.Ldloc, 4);
        c.EmitDelegate<Action<AreaData, List<string>>>((data, list) => {
            if(multiheartData.TryGetValue(data.SID, out MultiheartMetadata meta) && SaveData.TryGetData(data.ID, out var savedData)) {
                list.Clear();
                foreach(var heart in meta.Hearts) {
                    if (MTN.Journal.Has(heart.Texture))
                    {
                        if (savedData.unlockedHearts.Contains(heart.Name))
                            list.Add(heart.Texture);
                    }
                }
            }
        });

        c.GotoNext(i => i.MatchLdcR4(-32));
        c.Index++;
        c.Emit(OpCodes.Ldloc_2);
        c.Emit(OpCodes.Ldloc, 8);
        c.EmitDelegate(AddHeartIconsHook);
    }

    private static float AddHeartIconsHook(float value, AreaData data, OuiJournalPage.Row row) {
        if(!multiheartData.TryGetValue(data.SID, out var meta))
            return value;
        return meta.Spacing;
    }

    private void PostAreaLoad(On.Celeste.AreaData.orig_Load orig)
    {
        orig();
        foreach (var map in AreaData.Areas)
        {
            MultiheartMetadata meta;
            if (Everest.Content.TryGet("Maps/" + map.Mode[0].Path + ".multiheart.meta", out ModAsset metaFile) && metaFile.TryDeserialize(out meta))
            {
                multiheartData[map.SID] = multiheartData[map.SID.ToLower().DialogKeyify()] = meta;
            }

            AreaItemMetadata itemMeta;
            if (Everest.Content.TryGet("Maps/" + map.Mode[0].Path + ".items.meta", out ModAsset itemFile) && itemFile.TryDeserialize(out itemMeta))
            {
                itemData[map.Mode[0].Path] = itemMeta;
            }
        }
    }
}