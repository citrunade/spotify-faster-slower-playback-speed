// Audio graph shared by the offscreen document and the test page:
// input -> Signalsmith Stretch (pitch) -> rumble cut + bass-boost EQ -> dry + reverb + drum tail
// -> headroom trim -> safety limiter -> output.
import SignalsmithStretch from './lib/SignalsmithStretch.mjs';

// Load the worklet from the bundled file instead of a blob: URL (MV3 CSP forbids blob scripts).
SignalsmithStretch.moduleUrl = new URL('./lib/SignalsmithStretch.mjs', import.meta.url).href;

export const semitonesFor = (speed) => -12 * Math.log2(speed);
// Total shift. Tape mode: none, pitch follows speed like a record. Otherwise undo the speed's
// pitch change, then add the user's own shift.
export const shiftFor = (s) => (s.tape ? 0 : semitonesFor(s.speed) + (Number(s.pitch) || 0));

// Reverb room: a natural decay (exponential, not linear), highs dying faster than lows like a
// real room (no hiss or metallic shimmer), a few early reflections so it sounds like a space
// rather than a wash, and left / right different so it spreads wide.
// rt60Low / rt60High: seconds for lows / highs to fall 60 dB; preDelay: gap before the room
// answers; highCut: top of what goes into the room; duck: dB the room dips while the music
// itself is pushing (it opens up in the gaps, so the song stays clear).
export const REVERB = { rt60Low: 1.4, rt60High: 0.5, preDelay: 0.05, highCut: 4500, duck: 6 };

function makeImpulse(ctx) {
  const rate = ctx.sampleRate;
  const { rt60Low, rt60High } = REVERB;
  const len = Math.floor(rate * Math.min(4, rt60Low * 1.2));
  const buf = ctx.createBuffer(2, len, rate);
  const kLow = Math.log(1000) / rt60Low, kHigh = Math.log(1000) / rt60High;
  const split = 1 - Math.exp(-2 * Math.PI * 1800 / rate); // one-pole split at ~1.8 kHz
  const early = [[0.007, 0.5], [0.013, 0.38], [0.019, 0.3], [0.029, 0.24], [0.041, 0.18], [0.057, 0.13]];
  for (let c = 0; c < 2; c++) {
    const d = buf.getChannelData(c);
    let lp = 0;
    for (let i = 0; i < len; i++) {
      const t = i / rate;
      const n = Math.random() * 2 - 1;
      lp += split * (n - lp);
      const fadeIn = Math.min(1, t / 0.02); // tail builds up after the early reflections
      d[i] = (lp * Math.exp(-kLow * t) + (n - lp) * 0.6 * Math.exp(-kHigh * t)) * fadeIn * 0.5;
    }
    for (const [at, g] of early) {
      const i = Math.floor((at + (c ? 0.0031 : 0)) * rate); // offset per side = width
      d[i] += (c ? -g : g);
    }
  }
  return buf;
}

// Graphic-EQ bands of the bass boost: [Hz, share of the slider]. Neighbouring bands overlap, so
// the shares are a little under 1: the slider's dB is about what the lows really get.
const BASS_EQ = [[32, 0.8], [64, 0.75], [125, 0.55], [250, 0.3], [500, 0.1]];

export async function buildChain(ctx, input, settings) {
  const stretch = await SignalsmithStretch(ctx, {
    numberOfInputs: 1,
    numberOfOutputs: 1,
    outputChannelCount: [2],
  });
  input.connect(stretch);
  // Level meters for diagnostics (input before, output after pitch correction).
  const meterIn = ctx.createAnalyser(), meterOut = ctx.createAnalyser();
  meterIn.fftSize = meterOut.fftSize = 2048;
  input.connect(meterIn);
  stretch.connect(meterOut);
  const level = (an) => {
    const b = new Float32Array(an.fftSize); an.getFloatTimeDomainData(b);
    let s = 0; for (const v of b) s += v * v;
    const rms = Math.sqrt(s / b.length);
    return rms > 0 ? Math.round(20 * Math.log10(rms)) : -999;
  };
  let applied = null;
  let scheduled = null; // last pitch shift sent to the shifter

  // Bass: like an equalizer's "bass booster": the usual graphic-EQ bands (32 to 500 Hz), the
  // lowest raised most and each next one less, so the boost slopes smoothly into the mids.
  // Rumble below hearing is cut first (it only eats headroom and makes the limiter pump).
  const rumble = ctx.createBiquadFilter();
  rumble.type = 'highpass'; rumble.frequency.value = 20; rumble.Q.value = 0.707;
  const bassBands = BASS_EQ.map(([hz]) => {
    const f = ctx.createBiquadFilter();
    f.type = 'peaking'; f.frequency.value = hz; f.Q.value = 1.4; // one octave wide, like an EQ slider
    return f;
  });
  let bassOut = stretch.connect(rumble);
  for (const f of bassBands) bassOut = bassOut.connect(f);
  const eqOut = bassBands[bassBands.length - 1]; // end of the bass section

  // Everything meets here; a trim keeps headroom as bass / effects go up, then a limiter so
  // stacked effects can't clip. Softer limiter than before: no knee-less clamp, slower release.
  const trim = ctx.createGain();
  const limiter = ctx.createDynamicsCompressor();
  limiter.threshold.value = -1.5; limiter.knee.value = 3; limiter.ratio.value = 20;
  limiter.attack.value = 0.002; limiter.release.value = 0.25;
  trim.connect(limiter).connect(ctx.destination);

  const dry = ctx.createGain();
  const wet = ctx.createGain();
  // Reverb send: no lows (a booming bass in the reverb is the mud) and no harsh top; a short
  // pre-delay keeps the voice and drums clear in front of the room.
  const sendLow = ctx.createBiquadFilter(); sendLow.type = 'highpass'; sendLow.frequency.value = 220; sendLow.Q.value = 0.6;
  const sendLow2 = ctx.createBiquadFilter(); sendLow2.type = 'highpass'; sendLow2.frequency.value = 220; sendLow2.Q.value = 0.6;
  const sendHigh = ctx.createBiquadFilter(); sendHigh.type = 'lowpass'; sendHigh.frequency.value = REVERB.highCut; sendHigh.Q.value = 0.6;
  const preDelay = ctx.createDelay(0.2); preDelay.delayTime.value = REVERB.preDelay;
  const verb = ctx.createConvolver();
  verb.buffer = makeImpulse(ctx);
  eqOut.connect(dry).connect(trim);
  await ctx.audioWorklet.addModule(new URL('./drum-tail-worklet.js', import.meta.url).href);
  sendLow.connect(sendLow2).connect(sendHigh).connect(preDelay).connect(verb); // fed while reverb is up (see link)
  if (REVERB.duck > 0) {
    // The room dips while the music pushes, listening to the song itself (input 1).
    const duck = new AudioWorkletNode(ctx, 'reverb-duck', { numberOfInputs: 2, outputChannelCount: [2], processorOptions: { depth: REVERB.duck } });
    verb.connect(duck, 0, 0);
    sendLow.connect(duck, 0, 1);
    duck.connect(wet);
  } else verb.connect(wet);
  wet.connect(trim);

  // Drum tail: drum ranges only (kick ~50-110 Hz, snare body ~200 Hz, crack/hats above 5 kHz),
  // each to its own input of the worklet, which lengthens each hit's decay with its own sound.
  const tail = new AudioWorkletNode(ctx, 'drum-tail', { numberOfInputs: 3, outputChannelCount: [2] });
  const kick = ctx.createBiquadFilter(); kick.type = 'bandpass'; kick.frequency.value = 75; kick.Q.value = 0.9;
  const body = ctx.createBiquadFilter(); body.type = 'bandpass'; body.frequency.value = 200; body.Q.value = 1.0;
  const crack = ctx.createBiquadFilter(); crack.type = 'highpass'; crack.frequency.value = 5000;
  const drumBands = [kick, body, crack];
  drumBands.forEach((f, i) => f.connect(tail, 0, i)); // fed while drum tail is up (see link)
  tail.connect(trim);

  stretch.start();

  // Effects at 0 are taken out of the sound path, so they cost nothing (less work for the
  // audio thread = fewer dropouts on a busy computer). Taken out only after they faded.
  const linked = {}, unlinkTimers = {};
  const link = (name, on, connect, disconnect) => {
    clearTimeout(unlinkTimers[name]);
    if (on && !linked[name]) { connect(); linked[name] = true; }
    else if (!on && linked[name]) unlinkTimers[name] = setTimeout(() => { try { disconnect(); } catch {} linked[name] = false; }, 400);
  };

  const apply = (s, smooth = true) => {
    const t = ctx.currentTime;
    const set = (p, v) => (smooth ? p.setTargetAtTime(v, t, 0.05) : (p.value = v));
    const semitones = shiftFor(s);
    applied = { semitones: Math.round(semitones * 100) / 100, speed: s.speed, pitch: s.pitch, tape: !!s.tape };
    // Only re-program the shifter when the shift really changes: doing it on every bass /
    // reverb slider tick made the sound stutter while dragging.
    if (semitones !== scheduled) { stretch.schedule({ semitones }); scheduled = semitones; }
    const b = Number(s.bass) || 0;
    bassBands.forEach((f, i) => set(f.gain, b * BASS_EQ[i][1]));
    const r = Math.max(0, Math.min(1, s.reverb));
    // Equal-power style blend: wet rises, dry dips gently, overall loudness stays about the same.
    set(wet.gain, r * 1.1);
    set(dry.gain, 1 - r * 0.3);
    const tailAmt = Math.max(0, Math.min(1, Number(s.tail) || 0));
    set(tail.parameters.get('amount'), tailAmt);
    // Headroom: 40% of the bass boost, and a little for reverb / tail, so the limiter only
    // catches peaks instead of squeezing every kick (that squeeze was the pumping).
    set(trim.gain, Math.pow(10, -(Math.max(0, b) * 0.4 + r * 1.5 + tailAmt * 2.5) / 20));
    link('verb', r > 0, () => eqOut.connect(sendLow), () => eqOut.disconnect(sendLow));
    link('drum', tailAmt > 0, () => drumBands.forEach((f) => eqOut.connect(f)), () => drumBands.forEach((f) => eqOut.disconnect(f)));
  };
  apply(settings, false);

  const latency = await stretch.latency();
  return {
    stretch,
    output: limiter,
    latency,
    apply,
    diag: () => ({ ctx: ctx.state, inDb: level(meterIn), outDb: level(meterOut), applied }),
    disconnect() {
      try { input.disconnect(); } catch {}
      try { stretch.stop(); stretch.disconnect(); } catch {}
    },
  };
}
