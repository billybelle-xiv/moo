using Brio.Entities.Actor;
using Brio.Services.Models;
using System;
using System.Collections.Generic;

namespace Brio.Services;

/// <summary>What the last scene needed and couldn't find: one list, instead of a popup each.</summary>
public static class MissingThings
{
    public enum Kind { Mcdf, Collection, Profile, Glamourer, Person, Thing }

    public sealed class Entry
    {
        public required Kind Kind;
        public required string Who;   // whose it is, or what
        public required string What;  // what's wrong
        public string? Tip;           // more about it
        public bool PluginOff;        // the plugin that does this isn't running
        public ActorEntity? Actor;
        public ActorDTO? Saved;
        public bool Exact;            // the scene is at its own spot in the world
        public bool Fixed;
        public int Count = 1;
    }

    private static readonly object s_lock = new();
    private static readonly List<Entry> s_entries = [];

    /// <summary>Goes up when a scene is done loading with something missing, so the window opens once.</summary>
    public static int Shown { get; private set; }

    public static List<Entry> All { get { lock(s_lock) return [.. s_entries]; } }

    public static bool Any { get { lock(s_lock) return s_entries.Exists(e => !e.Fixed); } }

    public static void Clear()
    {
        lock(s_lock)
            s_entries.Clear();
    }

    public static void Add(Entry entry)
    {
        lock(s_lock)
        {
            // The same thing twenty times (a scattered prop) is one line.
            if(entry.Actor is null && s_entries.Find(e => e.Kind == entry.Kind && e.Actor is null && e.Who == entry.Who && e.What == entry.What) is { } same)
            {
                same.Count++;
                return;
            }
            // Tried again for the same person: the new answer counts.
            if(entry.Actor is not null)
                s_entries.RemoveAll(e => e.Kind == entry.Kind && ReferenceEquals(e.Actor, entry.Actor));
            s_entries.Add(entry);
        }
    }

    /// <summary>This one's own things are being looked for again.</summary>
    public static void Forget(ActorEntity actor)
    {
        lock(s_lock)
            s_entries.RemoveAll(e => ReferenceEquals(e.Actor, actor));
    }

    public static void Remove(Entry entry)
    {
        lock(s_lock)
            s_entries.Remove(entry);
    }

    public static void Show()
    {
        if(Any)
            Shown++;
    }
}
