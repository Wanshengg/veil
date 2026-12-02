using System;
using System.Collections.Generic;
using System.IO;
namespace Veil
{
    // Стабы зависимостей Zapret.cs для изолированного харнеса (без UI).
    static class Program
    {
        public static void Log(string msg) { Console.WriteLine("[log] " + msg); }
    }
    static class Engine
    {
        // Изолированный каталог во временной папке: state.ini харнеса НЕ трогает
        // пользовательский veil (%LOCALAPPDATA%/veil).
        public static string Dir
        {
            get { return Path.Combine(Path.GetTempPath(), "veil-wdtest", "app"); }
        }
    }
    static class Json
    {
        public static object Parse(string s) { return null; }
        public static Dictionary<string, object> AsObj(object o) { return new Dictionary<string, object>(); }
    }
}
