// Animates the drawn interviewer (InterviewerAvatar.razor): blinking, breathing, nodding and the mouth.
// The mouth follows the real audio when there is a stream (OpenAI voice). The browser's own
// speech gives us no audio to read, so there it moves on word boundaries and is only approximate.

let parts = null;
let state = 'idle';
let raf = 0;
let calm = false; // the user asked for less motion: only the mouth moves
let mouth = 0;
let word = 0;
let analyser = null;
let audio = null;
let samples = null;
let nextBlink = 0;

export function attach(svg) {
    detach();
    const part = name => svg.querySelector(`[data-part="${name}"]`);
    parts = { head: part('head'), body: part('body'), mouth: part('mouth'), lids: part('lids'), pupils: part('pupils'), brows: part('brows') };
    calm = matchMedia('(prefers-reduced-motion: reduce)').matches;
    raf = requestAnimationFrame(draw);
}

export function detach() {
    cancelAnimationFrame(raf);
    parts = null;
}

export function setState(value) { state = value; }

/** Called for each word the browser's voice says. */
export function pulse() { word = 1; }

/** Makes the mouth follow a live audio stream. */
export function follow(stream) {
    unfollow();
    audio = new AudioContext();
    analyser = audio.createAnalyser();
    analyser.fftSize = 512;
    samples = new Uint8Array(analyser.fftSize);
    audio.createMediaStreamSource(stream).connect(analyser);
}

export function unfollow() {
    audio?.close();
    audio = analyser = samples = null;
}

/** How open the mouth should be, from 0 to 1. */
function openness(now) {
    if (analyser) {
        analyser.getByteTimeDomainData(samples);
        let sum = 0;
        for (const s of samples) sum += ((s - 128) / 128) ** 2;
        return Math.min(1, Math.sqrt(sum / samples.length) * 6);
    }
    word *= 0.93;
    if (state !== 'speaking') return 0;
    return (0.4 + 0.5 * word) * (0.55 + 0.45 * Math.sin(now / 55) * Math.sin(now / 93));
}

function draw(now) {
    if (!parts) return;
    mouth += (openness(now) - mouth) * 0.35;
    parts.mouth.setAttribute('ry', (1.5 + mouth * 10).toFixed(2));
    parts.mouth.setAttribute('rx', (14 - mouth * 3).toFixed(2));
    if (!calm) moveBody(now);
    raf = requestAnimationFrame(draw);
}

function moveBody(now) {
    const t = now / 1000;
    const breath = Math.sin(t * 1.4);
    const nod = state === 'listening' ? Math.max(0, Math.sin(t * 0.9)) ** 12 * 5 * Math.abs(Math.sin(t * 6)) : 0;
    const tilt = state === 'thinking' ? 4 : Math.sin(t * 0.6) * (state === 'speaking' ? 2 : 0.8);
    parts.head.setAttribute('transform', `translate(0 ${(breath * 0.8 + nod + mouth * 1.5).toFixed(2)}) rotate(${tilt.toFixed(2)} 160 150)`);
    parts.body.setAttribute('transform', `translate(0 ${(breath * 1.2).toFixed(2)})`);
    parts.pupils.setAttribute('transform', state === 'thinking' ? 'translate(3 -3)' : `translate(${(Math.sin(t * 0.5) * 0.8).toFixed(2)} 0)`);
    parts.brows.setAttribute('transform', `translate(0 ${(state === 'thinking' ? -3 : -mouth * 1.5).toFixed(2)})`);

    if (now > nextBlink + 130) nextBlink = now + 2500 + Math.random() * 3000;
    parts.lids.setAttribute('opacity', now > nextBlink ? '1' : '0');
}
