using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Hosting;

public static class Patcher
{
    private delegate void LoadOrig(CancellationToken token);
    private delegate void LoadHook(LoadOrig orig, CancellationToken token);
    private delegate bool UnloadOrig();
    private delegate bool UnloadHook(UnloadOrig orig);
    private static readonly List<IDisposable> bootstrapHooks = new();

    internal static void Log(string message, Exception error = null) =>
        Console.WriteLine($"[MobileServerPatch] {message}{(error == null ? "" : Environment.NewLine + error)}");

    public static int Initialize(IntPtr arg, int sizeBytes)
    {
        if (bootstrapHooks.Count > 0) return 0;
        try
        {
            // 安全窗口：这里由 PatchSession.Initialize 在游戏主循环启动前调用。
            // 绝不能把 HostSession.Load() 留到 ModContent.Load —— 那是 tML 的后台加载线程，
            // 此时主线程已经在 Main.Update 里执行 Netplay.UpdateInMainThread，MonoMod 改写
            // 正在执行的方法体会直接 SIGILL（ExecutionEngineException: Illegal instruction）。
            try
            {
                HostSession.Load();
                Log("Hosting hooks installed before the game loop.");
            }
            catch (Exception ex)
            {
                HostSession.Unload();
                Log("Pre-loop hook installation failed; hosting stays unavailable.", ex);
            }

            bootstrapHooks.Add(new Hook(HostSession.Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)LoadContent));
            bootstrapHooks.Add(new Hook(HostSession.Method(typeof(ModLoader), "Unload"), (UnloadHook)UnloadMods));
            Log("Lifecycle hooks ready (0.1.1); hosting starts only from the menu or /mobilehost.");
            return 0;
        }
        catch (Exception ex)
        {
            Shutdown();
            Log("Bootstrap installation failed; rolled back.", ex);
            return -1;
        }
    }

    private static void LoadContent(LoadOrig orig, CancellationToken token)
    {
        // 后台线程重载：已经装好就直接透传，绝不在游戏循环运行期间改写方法体。
        if (HostSession.IsLoaded)
        {
            orig(token);
            return;
        }

        HostSession.Unload();
        if (Main.dedServ || ModLoader.Mods.Any(mod => mod.Name == "MobileServer"))
        {
            Log(Main.dedServ ? "Dedicated server: integrated host skipped." : "MobileServer mod is loaded; patch yields to the mod.");
            orig(token);
            return;
        }

        try
        {
            HostSession.Load();
            orig(token);
        }
        catch
        {
            HostSession.Unload();
            throw;
        }
    }

    private static bool UnloadMods(UnloadOrig orig)
    {
        HostSession.Unload();
        return orig();
    }

    // Used for rollback and by the real-runtime harness to verify hook ownership.
    internal static void Shutdown()
    {
        try { HostSession.Unload(); }
        finally
        {
            foreach (IDisposable hook in bootstrapHooks.AsEnumerable().Reverse()) hook.Dispose();
            bootstrapHooks.Clear();
        }
    }
}
