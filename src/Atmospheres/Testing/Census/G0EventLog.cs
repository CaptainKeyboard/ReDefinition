using System;
using System.Collections.Generic;
using System.Reflection;

namespace ReDefinition.Atmospheres
{
    // Census item 13 (P10's G0 contribution): the order in which KSP fires its scene and game-state events during the start's own scene
    // switches. Every named GameEvents field is subscribed by reflection, whatever its argument type (EventVoid or EventData<T>), so a
    // name the installed KSP does not have is a row "absent" instead of a compile error; each fire is noted with the frame, the real
    // time, the scene and its argument. Read only: the handlers record and return.
    internal sealed class G0EventLog
    {
        internal sealed class Fire
        {
            internal int Frame;
            internal double RealTime;
            internal string Scene = "", Event = "", Argument = "";
        }

        internal static readonly string[] Names =
        {
            "onGameSceneLoadRequested", "onGameSceneSwitchRequested", "onLevelWasLoaded", "onLevelWasLoadedGUIReady", "onGameStateCreated",
            "onGameStateLoad", "onGameStatePostLoad", "onGameStateSave", "onGameStateSaved", "onGameNewStart", "onFlightReady",
            "onPlanetariumTargetChanged"
        };

        private readonly List<Fire> fires = new List<Fire>();
        private readonly List<Action> removers = new List<Action>();
        internal readonly List<string> Absent = new List<string>();
        internal readonly List<string> Subscribed = new List<string>();

        internal IList<Fire> Fires
        {
            get { return fires; }
        }

        internal void Subscribe()
        {
            foreach (string name in Names)
            {
                try
                {
                    FieldInfo f = typeof(GameEvents).GetField(name, BindingFlags.Public | BindingFlags.Static);
                    object evt = f != null ? f.GetValue(null) : null;
                    if (evt == null)
                    {
                        Absent.Add(name);
                        continue;
                    }
                    var plain = evt as EventVoid;
                    if (plain != null)
                    {
                        string captured = name;
                        EventVoid.OnEvent handler = () => Note(captured, "");
                        plain.Add(handler);
                        removers.Add(() => plain.Remove(handler));
                        Subscribed.Add(name);
                        continue;
                    }
                    Type t = evt.GetType();
                    if (!t.IsGenericType || t.GetGenericTypeDefinition() != typeof(EventData<>))
                    {
                        Absent.Add(name + " (of type " + t.Name + ")");
                        continue;
                    }
                    Type arg = t.GetGenericArguments()[0];
                    Type onEvent = typeof(EventData<>).GetNestedType("OnEvent").MakeGenericType(arg);
                    var target = new Handler(this, name);
                    MethodInfo method = typeof(Handler).GetMethod("On", BindingFlags.Instance | BindingFlags.Public).MakeGenericMethod(arg);
                    Delegate d = Delegate.CreateDelegate(onEvent, target, method);
                    MethodInfo add = t.GetMethod("Add", new[] { onEvent });
                    MethodInfo remove = t.GetMethod("Remove", new[] { onEvent });
                    add.Invoke(evt, new object[] { d });
                    removers.Add(() => remove.Invoke(evt, new object[] { d }));
                    Subscribed.Add(name);
                }
                catch (Exception e)
                {
                    Absent.Add(name + " (" + e.GetType().Name + ": " + e.Message + ")");
                }
            }
        }

        internal void Unsubscribe()
        {
            foreach (Action remove in removers)
            {
                try
                {
                    remove();
                }
                catch (Exception)
                {
                    // The event is gone with the game.
                }
            }
            removers.Clear();
        }

        private void Note(string name, string argument)
        {
            fires.Add(new Fire
            {
                Frame = UnityEngine.Time.frameCount,
                RealTime = UnityEngine.Time.realtimeSinceStartup,
                Scene = HighLogic.LoadedScene.ToString(),
                Event = name,
                Argument = argument ?? ""
            });
        }

        // The argument as text: a FromToAction by its from and to, anything else by ToString.
        internal static string Describe(object data)
        {
            if (data == null) return "null";
            Type t = data.GetType();
            if (t.IsGenericType && t.Name.StartsWith("FromToAction", StringComparison.Ordinal))
            {
                object from = t.GetField("from") != null ? t.GetField("from").GetValue(data) : null;
                object to = t.GetField("to") != null ? t.GetField("to").GetValue(data) : null;
                return Convert.ToString(from) + " -> " + Convert.ToString(to);
            }
            if (data is ConfigNode) return "ConfigNode " + ((ConfigNode)data).name;
            if (data is Game) return "Game " + ((Game)data).Title;
            return Convert.ToString(data);
        }

        // The target of one EventData<T> subscription.
        public sealed class Handler
        {
            private readonly G0EventLog owner;
            private readonly string name;

            internal Handler(G0EventLog owner, string name)
            {
                this.owner = owner;
                this.name = name;
            }

            public void On<T>(T data)
            {
                string text;
                try
                {
                    text = Describe(data);
                }
                catch (Exception e)
                {
                    text = "unreadable (" + e.GetType().Name + ")";
                }
                owner.Note(name, text);
            }
        }
    }
}
