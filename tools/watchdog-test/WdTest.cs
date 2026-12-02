using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Veil;

// TDD-харнес watchdog-фикса (запуск: tools/watchdog-test/run.sh).
//  A: Stop() при proc=null убивает свой winws по OwnPid — не оставляет сироту.
//  B: AdoptRunning() присваивает одиночный живой winws (proc=null, pid=0).
//  C: AdoptRunning() не присваивает при 0 или >1 winws.
// Seam Zapret.WinwsProcs изолирует тесты от реального winws пользователя.
// Fake-winws = копия PING.EXE (жив 120с), создаётся run.sh во временной папке.
static class WdTest
{
    static string FakeExe = Path.Combine(Path.GetTempPath(), "veil-wdtest", "winws.exe");
    static int fails = 0;

    static Process SpawnFake()
    {
        var psi = new ProcessStartInfo(FakeExe, "-n 120 127.0.0.1");
        psi.CreateNoWindow = true; psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        return Process.Start(psi);
    }
    static void Check(string name, bool cond)
    {
        Console.WriteLine((cond ? "PASS " : "FAIL ") + name);
        if (!cond) fails++;
    }
    static bool Dead(Process p) { try { p.Refresh(); return p.HasExited; } catch { return true; } }

    static int Main()
    {
        Directory.CreateDirectory(Engine.Dir);
        Process a = null, b = null, c = null;
        try
        {
            // TEST A: Stop() при proc=null убивает winws по OwnPid (не оставляет сироту).
            a = SpawnFake(); Thread.Sleep(400);
            Zapret.WinwsProcs = delegate { return new Process[] { a }; };
            Zapret.StateSet("pid", a.Id.ToString());   // proc остаётся null
            Zapret.Stop();
            Thread.Sleep(600);
            Check("A: Stop killed own winws via OwnPid when proc=null", Dead(a));
            Check("A: pid reset to 0", Zapret.OwnPid == 0);

            // TEST B: AdoptRunning присваивает одиночный живой winws (proc=null, pid=0).
            b = SpawnFake(); Thread.Sleep(400);
            Zapret.WinwsProcs = delegate { return new Process[] { b }; };
            Zapret.StateSet("pid", "0");
            bool adopted = Zapret.AdoptRunning();
            Check("B: AdoptRunning returned true", adopted);
            Check("B: OwnPid == adopted winws pid", Zapret.OwnPid == b.Id);
            Check("B: IsRunning after adopt", Zapret.IsRunning);
            Check("B: ForeignRunning false (winws now own)", !Zapret.ForeignRunning);
            Zapret.Stop(); Thread.Sleep(500);          // сброс proc + убить b

            // TEST C: AdoptRunning не присваивает при 0 или >1 winws.
            Zapret.WinwsProcs = delegate { return new Process[0]; };
            Zapret.StateSet("pid", "0");
            Check("C: AdoptRunning false with 0 winws", !Zapret.AdoptRunning());
            b = SpawnFake(); c = SpawnFake(); Thread.Sleep(400);
            Zapret.WinwsProcs = delegate { return new Process[] { b, c }; };
            Check("C: AdoptRunning false with 2 winws", !Zapret.AdoptRunning());
        }
        catch (Exception ex) { Console.WriteLine("HARNESS EXCEPTION: " + ex); fails++; }
        finally
        {
            foreach (var p in new Process[] { a, b, c })
                try { if (p != null && !p.HasExited) p.Kill(); } catch { }
        }
        Console.WriteLine(fails == 0 ? "ALL PASS" : (fails + " FAILED"));
        return fails == 0 ? 0 : 1;
    }
}
