using System;
using System.IO;
using System.Media;

namespace AgOpenGPS
{
    public class CSound
    {
        // REQ 2026-12-02-1: a SoundPlayer shares one winmm channel - every Play() cuts off whatever is sounding.
        // Every sound here is a Snd: its Play() is the SoundPlayer's and also notes until when it sounds, so the
        // direction tone can wait for silence (Busy) instead of cutting a section / lift / alarm sound off. The
        // callers keep calling .Play() on the fields (the field type picks the Snd's Play).
        public sealed class Snd : SoundPlayer
        {
            private readonly CSound owner;
            private readonly double seconds;

            public Snd(CSound owner, Stream wav, double seconds) : base(wav)
            {
                this.owner = owner;
                this.seconds = seconds;
            }

            public new void Play()
            {
                base.Play();
                owner.busyUntil = DateTime.UtcNow.AddSeconds(seconds);
            }
        }

        private DateTime busyUntil = DateTime.MinValue;

        /// <summary>true while the sound last started is still sounding</summary>
        public bool Busy { get { return DateTime.UtcNow < busyUntil; } }

        //sound objects - wave files in resources
        public readonly Snd sndBoundaryAlarm, sndUTurnTooClose, sndAutoSteerOn, sndAutoSteerOff, sndHydLiftUp, sndHydLiftDn,
            sndRTKAlarm, sndSectionOn, sndSectionOff, sndHeadland, sndRTKRecoverd;

        // Turn maneuver signals (REQ 2026-11-16-1), generated here - no sound files:
        // in the zone where the turn may start, turn started (rising), turn finished (falling)
        public readonly Snd sndTurnZone, sndTurnStart, sndTurnEnd;
        // REQ 2026-12-02-1: the direction tone - one soft 520 Hz tone of 0.5 s with soft edges (60 ms), played every
        // 0.6 s while the driver has to change the direction (K turn, a turn run past its start)
        public readonly Snd sndTurnShuttle;

        /// <summary>
        /// A wave file from the resources and its length (s) from its header: data size / byte rate. The length is
        /// read from a stream of its own - Properties.Resources hands out a new stream on every call, and the one the
        /// SoundPlayer loads must stay at its start (a moved position gives "wave header is corrupt").
        /// </summary>
        private Snd Wav(Func<Stream> res, double fallback)
        {
            return new Snd(this, res(), WavSeconds(res(), fallback));
        }

        private static double WavSeconds(Stream s, double fallback)
        {
            try
            {
                using (s)
                {
                    var r = new BinaryReader(s);
                    if (new string(r.ReadChars(4)) != "RIFF") return fallback;
                    r.ReadInt32();
                    if (new string(r.ReadChars(4)) != "WAVE") return fallback;
                    int byteRate = 0;
                    while (s.Position + 8 <= s.Length)
                    {
                        string id = new string(r.ReadChars(4));
                        int size = r.ReadInt32();
                        long next = s.Position + size + (size & 1);
                        if (id == "fmt ")
                        {
                            r.ReadInt16(); r.ReadInt16(); r.ReadInt32();
                            byteRate = r.ReadInt32();
                        }
                        else if (id == "data")
                        {
                            if (byteRate <= 0 || size <= 0) return fallback;
                            double sec = size / (double)byteRate;
                            return sec > 0 && sec < 60 ? sec : fallback;
                        }
                        s.Position = next;
                    }
                }
            }
            catch (Exception)
            {
            }
            return fallback;
        }

        private Snd Tone(double[] freqs, int msEach, int fadeMs = 8)
        {
            return new Snd(this, ToneWav(freqs, msEach, fadeMs), ToneSeconds(freqs, msEach));
        }

        /// <summary>length of a tone made by ToneWav, from its sample count (s)</summary>
        private static double ToneSeconds(double[] freqs, int msEach)
        {
            const int rate = 22050;
            int nEach = rate * msEach / 1000, gap = rate * 30 / 1000;
            return (freqs.Length * nEach + (freqs.Length - 1) * gap) / (double)rate;
        }

        /// <summary>Short sine tones one after another as an in-memory WAV (16 bit mono, 22.05 kHz).</summary>
        private static Stream ToneWav(double[] freqs, int msEach, int fadeMs)
        {
            const int rate = 22050;
            int nEach = rate * msEach / 1000, gap = rate * 30 / 1000;
            int total = freqs.Length * nEach + (freqs.Length - 1) * gap;
            var ms = new MemoryStream(44 + total * 2);
            var w = new BinaryWriter(ms);
            w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + total * 2);
            w.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' }); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(total * 2);
            int fade = Math.Max(1, rate * fadeMs / 1000);
            for (int f = 0; f < freqs.Length; f++)
            {
                for (int i = 0; i < nEach; i++)
                {
                    double env = Math.Min(1.0, Math.Min(i, nEach - 1 - i) / (double)fade);
                    w.Write((short)(Math.Sin(2 * Math.PI * freqs[f] * i / rate) * env * 14000));
                }
                if (f < freqs.Length - 1) for (int i = 0; i < gap; i++) w.Write((short)0);
            }
            w.Flush();
            ms.Position = 0;
            return ms;
        }


        public bool isBoundAlarming, isRTKAlarming;
        public bool RTKWasAlarming = false;


        public bool isSteerSoundOn, isTurnSoundOn, isHydLiftSoundOn, isSectionsSoundOn;

        public bool isHydLiftChange;

        public CSound()
        {
            isSteerSoundOn = Properties.Settings.Default.setSound_isAutoSteerOn;
            isHydLiftSoundOn = Properties.Settings.Default.setSound_isHydLiftOn;
            isTurnSoundOn = Properties.Settings.Default.setSound_isUturnOn;
            isSectionsSoundOn = Properties.Settings.Default.setSound_isSectionsOn;

            sndBoundaryAlarm = Wav(() => Properties.Resources.Alarm10, 2.0);
            sndUTurnTooClose = Wav(() => Properties.Resources.TF012, 1.5);
            sndAutoSteerOn = Wav(() => Properties.Resources.SteerOn, 1.0);
            sndAutoSteerOff = Wav(() => Properties.Resources.SteerOff, 1.0);
            sndHydLiftUp = Wav(() => Properties.Resources.HydUp, 1.5);
            sndHydLiftDn = Wav(() => Properties.Resources.HydDown, 1.5);
            sndRTKAlarm = Wav(() => Properties.Resources.rtk_lost, 2.0);
            sndSectionOn = Wav(() => Properties.Resources.SectionOn, 1.0);
            sndSectionOff = Wav(() => Properties.Resources.SectionOff, 1.0);
            sndHeadland = Wav(() => Properties.Resources.Headland, 1.5);
            sndRTKRecoverd = Wav(() => Properties.Resources.rtk_back, 2.0);
            sndTurnZone = Tone(new[] { 880.0 }, 90);
            sndTurnStart = Tone(new[] { 660.0, 990.0 }, 120);
            sndTurnEnd = Tone(new[] { 990.0, 660.0 }, 120);
            sndTurnShuttle = Tone(new[] { 520.0 }, 500, 60);
        }
    }
}