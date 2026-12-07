// "Drum tail": makes each drum hit ring out longer with its OWN sound (no added noise).
// Three inputs, one per drum range (kick, snare body, cymbal crack). For each range two
// loudness envelopes run: one follows the sound closely, the other jumps up with each hit and
// lets go slowly. While a hit is dying away the slow one stays above the close one; the gap
// between them is the boost given to that range, added next to the original. On the hit
// itself both are level (no boost, the attack keeps its punch); on steady sound (pads, a dense
// mix) both stay level too, so nothing else in the song swells.
const BANDS = [
  // close-envelope release (s), longest let-go (s), most boost (x)
  { follow: 0.04, hold: 0.55, max: 1.8 }, // kick: slow follower (low notes ripple), modest boost
  { follow: 0.025, hold: 0.7, max: 3.0 }, // snare body
  { follow: 0.01, hold: 0.45, max: 2.4 }, // crack / hats: shorter, so cymbals don't wash
];

class DrumTail extends AudioWorkletProcessor {
  static get parameterDescriptors() {
    return [{ name: 'amount', defaultValue: 0, minValue: 0, maxValue: 1, automationRate: 'k-rate' }];
  }

  constructor() {
    super();
    const c = (sec) => Math.exp(-1 / (sec * sampleRate));
    this.c = c;
    this.atk = c(0.0008);
    this.smooth = c(0.003);
    this.floor = 0.0015; // about -56 dB: quieter than this is never lifted (no hiss pumping up)
    this.state = BANDS.map((b) => ({ ...b, rel: c(b.follow), fast: 0, slow: 0, g: 0, holdFor: -1, holdC: 0 }));
  }

  process(inputs, outputs, params) {
    const output = outputs[0];
    const amount = params.amount[0];
    const n = output[0].length;
    for (let c = 0; c < output.length; c++) output[c].fill(0);
    if (amount <= 0) return true;
    for (let b = 0; b < this.state.length; b++) {
      const input = inputs[b];
      if (!input || !input.length) continue;
      const st = this.state[b];
      // The let-go time grows with the slider: a little longer at low settings, much longer at 100%.
      const hold = st.hold * (0.35 + 0.65 * amount);
      if (st.holdFor !== hold) { st.holdC = this.c(hold); st.holdFor = hold; }
      const extra = (st.max - 1) * amount;
      for (let i = 0; i < n; i++) {
        let x = 0;
        for (const ch of input) { const v = Math.abs(ch[i]); if (v > x) x = v; }
        st.fast = x > st.fast ? this.atk * st.fast + (1 - this.atk) * x : st.rel * st.fast + (1 - st.rel) * x;
        st.slow = st.fast > st.slow ? st.fast : st.holdC * st.slow + (1 - st.holdC) * st.fast;
        let target = 0;
        if (st.slow > this.floor) {
          const ratio = st.slow / Math.max(st.fast, this.floor);
          target = Math.min(1, ratio - 1) * extra; // reaches full boost once the hit fell ~6 dB
        }
        st.g = this.smooth * st.g + (1 - this.smooth) * target;
        for (let c = 0; c < output.length; c++) {
          const src = input[c] || input[0];
          output[c][i] += src[i] * st.g;
        }
      }
    }
    return true;
  }
}

registerProcessor('drum-tail', DrumTail);

// Reverb ducking. Input 0: the reverb; input 1: the song going into it. A close and a slower
// loudness envelope of the song are compared: while the close one is above (a phrase, a hit,
// a sung word) the reverb dips by up to `depth` dB; in the gaps it comes back, so the room is
// heard between the notes instead of blurring them.
class ReverbDuck extends AudioWorkletProcessor {
  constructor(opts) {
    super();
    const c = (sec) => Math.exp(-1 / (sec * sampleRate));
    this.depth = (opts.processorOptions && opts.processorOptions.depth) || 6;
    this.fAtk = c(0.01); this.fRel = c(0.12); this.sAtk = c(0.6); this.sRel = c(0.6);
    this.smooth = c(0.03);
    this.fast = 0; this.slow = 0; this.g = 1;
  }
  process(inputs, outputs) {
    const wet = inputs[0], key = inputs[1], out = outputs[0];
    const n = out[0].length;
    for (let i = 0; i < n; i++) {
      let x = 0;
      if (key && key.length) for (const ch of key) x += ch[i] * ch[i];
      x = Math.sqrt(x);
      this.fast = x > this.fast ? this.fAtk * this.fast + (1 - this.fAtk) * x : this.fRel * this.fast + (1 - this.fRel) * x;
      this.slow = x > this.slow ? this.sAtk * this.slow + (1 - this.sAtk) * x : this.sRel * this.slow + (1 - this.sRel) * x;
      // dB the close envelope stands above the slow one, past a 1 dB dead zone, times 2.
      const over = (20 * Math.log10((this.fast + 1e-6) / (this.slow + 1e-6)) - 1) * 2;
      const dip = Math.min(this.depth, Math.max(0, over));
      const target = Math.pow(10, -dip / 20);
      this.g = this.smooth * this.g + (1 - this.smooth) * target;
      for (let c = 0; c < out.length; c++) {
        const src = wet && wet.length ? (wet[c] || wet[0]) : null;
        out[c][i] = src ? src[i] * this.g : 0;
      }
    }
    return true;
  }
}

registerProcessor('reverb-duck', ReverbDuck);
