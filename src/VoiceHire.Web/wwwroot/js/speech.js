// Free voice mode: the browser's own speech recognition and speech synthesis around the text interview.
// The server only ever sees text. Listening pauses while the interviewer speaks, because without a
// headset the microphone would hear the interviewer and treat it as the candidate's answer.

import * as avatar from './avatar.js';

const SILENCE_MS = 4000;
const Recognition = window.SpeechRecognition ?? window.webkitSpeechRecognition;

let dotnet = null;
let previewEl = null;
let recognition = null;
let mode = 'off'; // off | listening | thinking | speaking
let muted = false;
let answer = '';
let interim = '';
let silenceTimer = 0;
let speechRun = 0;

export function start(dotnetRef, previewElement) {
    if (!Recognition || !window.speechSynthesis) {
        throw new Error('Free voice needs Microsoft Edge or Google Chrome. Use text chat in this browser.');
    }
    stop();
    dotnet = dotnetRef;
    previewEl = previewElement;
    muted = false;
    setMode('thinking');
}

export function stop() {
    speechRun++;
    mode = 'off';
    clearTimeout(silenceTimer);
    window.speechSynthesis?.cancel();
    endRecognition();
    answer = interim = '';
    showPreview();
}

export function listen() {
    if (mode === 'off') return;
    answer = interim = '';
    showPreview();
    setMode('listening');
    if (!muted) beginRecognition();
}

export function setMuted(value) {
    muted = value;
    if (mode !== 'listening') return;
    if (muted) { clearTimeout(silenceTimer); endRecognition(); } else beginRecognition();
}

/** Sends what has been said so far without waiting for silence. */
export function submit() {
    if (mode !== 'listening') return;
    const text = `${answer} ${interim}`.trim();
    if (!text) return;
    clearTimeout(silenceTimer);
    endRecognition();
    answer = interim = '';
    showPreview();
    setMode('thinking');
    notify('OnSpeechAnswer', text);
}

/** Used when the candidate types instead: stops listening until the reply arrives. */
export function pause() {
    if (mode === 'off') return;
    clearTimeout(silenceTimer);
    endRecognition();
    answer = interim = '';
    showPreview();
    setMode('thinking');
}

/** For .NET: returns at once, because speaking can take longer than an interop call may. */
export function say(text, thenListen) { speak(text, thenListen); }

async function speak(text, thenListen) {
    if (mode === 'off') return;
    const run = ++speechRun;
    window.speechSynthesis.cancel();
    setMode('speaking');
    const voice = await pickVoice();
    // Long utterances are cut off by some voices, so speak a sentence at a time.
    const sentences = text.replace(/[`*#_]/g, '').match(/[^.!?\n]+[.!?]*\s*/g) ?? [];
    for (const sentence of sentences) {
        if (run !== speechRun) return;
        if (sentence.trim()) await utter(sentence.trim(), voice);
    }
    if (run !== speechRun || mode === 'off') return;
    if (thenListen) listen(); else setMode('thinking');
}

/** The candidate wants to answer already. */
export function interrupt() {
    if (mode !== 'speaking') return;
    speechRun++;
    window.speechSynthesis.cancel();
    listen();
}

function utter(text, voice) {
    return new Promise(resolve => {
        const u = new SpeechSynthesisUtterance(text);
        if (voice) { u.voice = voice; u.lang = voice.lang; } else u.lang = 'en-US';
        u.onboundary = () => avatar.pulse();
        // Browsers sometimes never report the end, which would leave the interview stuck.
        const guard = setTimeout(finish, 5000 + text.length * 150);
        function finish() { clearTimeout(guard); resolve(); }
        u.onend = u.onerror = finish;
        window.speechSynthesis.speak(u);
    });
}

async function pickVoice() {
    let voices = window.speechSynthesis.getVoices();
    if (voices.length === 0) {
        await new Promise(resolve => {
            window.speechSynthesis.addEventListener('voiceschanged', resolve, { once: true });
            setTimeout(resolve, 1000);
        });
        voices = window.speechSynthesis.getVoices();
    }
    const english = voices.filter(v => v.lang.startsWith('en'));
    return english.find(v => /natural/i.test(v.name)) ?? english.find(v => /google/i.test(v.name)) ?? english[0] ?? null;
}

function beginRecognition() {
    if (recognition) return;
    const r = new Recognition();
    recognition = r;
    r.lang = 'en-US';
    r.continuous = true;
    r.interimResults = true;
    r.onresult = e => {
        if (r !== recognition) return;
        interim = '';
        for (let i = e.resultIndex; i < e.results.length; i++) {
            const text = e.results[i][0].transcript;
            if (e.results[i].isFinal) answer = `${answer} ${text}`.trim(); else interim += text;
        }
        showPreview();
        clearTimeout(silenceTimer);
        silenceTimer = setTimeout(submit, SILENCE_MS);
    };
    r.onerror = e => {
        if (r !== recognition) return;
        const messages = {
            'not-allowed': 'Microphone access was blocked. Allow it from the icon in the address bar, or type your answers.',
            'service-not-allowed': 'Speech recognition is turned off in this browser. Type your answers instead.',
            'audio-capture': 'No microphone was found. Plug one in, or type your answers.',
            'network': 'The browser could not reach its speech service. Check your internet connection, or type your answers.'
        };
        const message = messages[e.error];
        if (message) { muted = true; recognition = null; notify('OnSpeechError', message); }
    };
    r.onend = () => {
        if (r !== recognition) return;
        recognition = null;
        // Browsers stop listening by themselves after a while; carry on until the answer is sent.
        setTimeout(() => { if (mode === 'listening' && !muted) beginRecognition(); }, 250);
    };
    r.start();
}

function endRecognition() {
    const r = recognition;
    recognition = null;
    try { r?.abort(); } catch { }
}

function setMode(value) {
    mode = value;
    notify('OnSpeechMode', value);
}

function showPreview() {
    if (previewEl) previewEl.textContent = `${answer} ${interim}`.trim();
}

function notify(method, arg) {
    dotnet?.invokeMethodAsync(method, arg).catch(() => { });
}
