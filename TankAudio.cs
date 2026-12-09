using Godot;
using System.Collections.Generic;

internal sealed class TankAudio
{
    private static readonly Aabb TankBounds = new(Vector3.Zero, ParticleSolver.Tank);
    private readonly AudioStreamPlayer _entry, _ring, _stir, _slosh;
    private readonly List<(bool Wet, float Speed, float LastEntry)> _contacts = new();
    private Vector3 _previousDown = Vector3.Down;
    private float _stirLevel, _sloshLevel, _time;
    private float _lastEntry = float.NegativeInfinity;
    internal int Generation { get; private set; }

    internal TankAudio(Node parent)
    {
        _entry = AddPlayer("ToyEntry", "toy_entry", false);
        _ring = AddPlayer("RingEntry", "ring_entry", false);
        _stir = AddPlayer("WaterStir", "stir", true);
        _slosh = AddPlayer("TankSlosh", "slosh", true);

        AudioStreamPlayer AddPlayer(string name, string file, bool loop)
        {
            var stream = GD.Load<AudioStreamWav>($"res://Audio/Water/{file}.wav");
            if (loop)
            {
                stream.LoopEnd = Mathf.RoundToInt((float)stream.GetLength() * stream.MixRate);
                stream.LoopMode = AudioStreamWav.LoopModeEnum.Forward;
            }
            var player = new AudioStreamPlayer { Name = name, Stream = stream };
            parent.AddChild(player);
            return player;
        }
    }

    internal void Advance(WaterStir stir, Vector3 down, float dt)
    {
        _time += dt;
        float force = stir.Acceleration.Length();
        if (force > 0 && !TankBounds.IntersectsSegment(stir.Origin, stir.Origin + stir.Direction * 64))
            force = 0;
        float tiltRate = _previousDown.AngleTo(down) / dt;
        _previousDown = down;
        FollowMotion(_stir, ref _stirLevel, Mathf.Clamp(force / 30f, 0, 1), dt, 0.09f);
        FollowMotion(_slosh, ref _sloshLevel, Mathf.Clamp(tiltRate / 1.4f, 0, 1), dt, 0.30f);
    }

    private static void FollowMotion(AudioStreamPlayer player, ref float level, float target, float dt, float decay)
    {
        level = Mathf.Lerp(target, level, Mathf.Exp(-dt / (target > level ? 0.028f : decay)));
        if (level < 0.012f)
        {
            if (player.Playing) player.Stop();
            return;
        }
        player.VolumeDb = Mathf.LinearToDb(level) - 3;
        if (!player.Playing) player.Play();
    }

    internal void OnWaterContacts(BodyWaterContact[] contacts)
    {
        float strongest = 0;
        BodyShape shape = BodyShape.Cube;
        for (int i = 0; i < contacts.Length; i++)
        {
            var contact = contacts[i];
            bool first = i == _contacts.Count;
            if (first) _contacts.Add((false, 0, float.NegativeInfinity));
            var old = _contacts[i];
            // Hysteresis keeps a floating toy from splashing again on every ripple.
            bool wet = contact.Immersion > (old.Wet ? 0.002f : 0.016f);
            float speed = Mathf.Max(contact.Speed, old.Speed);
            float last = old.LastEntry;
            if (wet && !old.Wet && _time - last > 0.45f && (float.IsNegativeInfinity(last) || speed > 0.65f))
            {
                last = _time;
                float strength = Mathf.Clamp(0.34f + speed * 0.17f, 0.34f, 1.0f);
                if (strength > strongest) { strongest = strength; shape = contact.Shape; }
            }
            _contacts[i] = (wet, contact.Speed, last);
        }
        if (strongest == 0 || _time - _lastEntry < 0.065f) return;
        _lastEntry = _time;
        var player = shape == BodyShape.SwimRing ? _ring : _entry;
        player.VolumeDb = Mathf.LinearToDb(strongest) - 2;
        player.Play();
    }

    internal void Silence(Vector3 down, bool clearBodies = false)
    {
        Generation++;
        _previousDown = down;
        _stirLevel = _sloshLevel = 0;
        _stir.Stop();
        _slosh.Stop();
        _entry.Stop();
        _ring.Stop();
        if (clearBodies)
        {
            _contacts.Clear();
            _lastEntry = float.NegativeInfinity;
        }
    }
}
