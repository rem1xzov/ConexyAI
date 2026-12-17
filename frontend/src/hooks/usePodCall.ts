import { useEffect, useRef, useState } from 'react';
import { isAxiosError } from 'axios';
import http from '../api/client';
import type { PodMessage } from '../types/pods';

type Status =
  | 'connecting'
  | 'listening'
  | 'recording'
  | 'transcribing'
  | 'thinking'
  | 'speaking'
  | 'reconnecting'
  | 'speechError'
  | 'speakerError'
  | 'workError'
  | 'micError';
export const callTime = (seconds: number) =>
  Math.floor(seconds / 60) + ':' + String(seconds % 60).padStart(2, '0');

class VoiceSession {
  readonly id = crypto.randomUUID();
  readonly started = Date.now();
  private context = new AudioContext();
  private stream?: MediaStream;
  private mic?: AudioWorkletNode;
  private frames: Int16Array[] = [];
  private speech = false;
  private loud = 0;
  private quiet = 0;
  private threshold = 0.012;
  private heartbeat?: number;
  private disconnected = false;
  private abort = new AbortController();
  private player?: AudioBufferSourceNode;
  private utterance?: SpeechSynthesisUtterance;
  private output = 0;
  private incoming = 0;
  private current = '';
  private consumed = 0;
  private queue = Promise.resolve();
  private synth = Promise.resolve();
  private joined = false;
  private muted = false;
  private silent = false;
  silence(value: boolean) {
    this.silent = value;
    if (value) this.interrupt();
  }
  private asTask = false;
  private get path() {
    return this.url + '/calls/' + this.id;
  }
  constructor(
    private url: string,
    private language: string,
    private status: (s: Status) => void,
    private refresh: () => Promise<void>,
    private resetTask: () => void,
  ) {}

  async start() {
    await this.context.resume();
    if (this.abort.signal.aborted) return;
    const stream = await navigator.mediaDevices.getUserMedia({
      audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1 },
    });
    if (this.abort.signal.aborted) {
      stream.getTracks().forEach((t) => t.stop());
      return;
    }
    this.stream = stream;
    stream.getAudioTracks()[0].onended = () => {
      this.status('micError');
      this.stop();
    };
    await this.context.audioWorklet.addModule('/pod-mic.js');
    if (this.abort.signal.aborted) return;
    await http.put(this.path, null, { signal: this.abort.signal, timeout: 12000 });
    this.joined = true;
    if (this.abort.signal.aborted) {
      this.endMarker();
      return;
    }
    this.mic = new AudioWorkletNode(this.context, 'pod-mic');
    this.mic.port.onmessage = (e) => this.frame(e.data);
    this.context.createMediaStreamSource(stream).connect(this.mic);
    this.mic.connect(this.context.destination);
    this.status('listening');
    this.heartbeat = window.setInterval(async () => {
      try {
        await http.put(this.path, null, { signal: this.abort.signal, timeout: 12000 });
        if (this.context.state === 'suspended') await this.context.resume();
        if (this.disconnected) {
          this.disconnected = false;
          this.status('listening');
        }
      } catch (e) {
        if (this.abort.signal.aborted) return;
        if (isAxiosError(e) && [404, 409, 401].includes(e.response?.status ?? 0)) {
          this.stop();
          this.status('micError');
        } else {
          this.disconnected = true;
          this.status('reconnecting');
        }
      }
    }, 20000);
    void this.refresh();
  }
  private endMarker() {
    void http
      .post(this.path + '/end')
      .then(this.refresh)
      .catch(() => undefined);
  }
  stop() {
    if (this.abort.signal.aborted) return;
    this.abort.abort();
    this.interrupt();
    clearInterval(this.heartbeat);
    this.stream?.getTracks().forEach((t) => t.stop());
    this.mic?.port.close();
    this.mic?.disconnect();
    this.frames = [];
    void this.context.close();
    if (this.joined) this.endMarker();
  }
  mute(value: boolean) {
    this.muted = value;
    this.stream?.getTracks().forEach((t) => (t.enabled = !value));
    this.frames = [];
    this.speech = false;
    this.quiet = this.loud = 0;
    if (!value && this.context.state === 'suspended') void this.context.resume();
  }
  task(value: boolean) {
    this.asTask = value;
  }
  interrupt() {
    this.output++;
    this.current = '';
    this.player?.stop();
    this.player = undefined;
    if (this.utterance) window.speechSynthesis.cancel();
    this.utterance = undefined;
    this.synth = Promise.resolve();
  }
  private frame(frame: Int16Array) {
    if (this.muted || this.abort.signal.aborted) return;
    let power = 0;
    for (const n of frame) power += n * n;
    const rms = Math.sqrt(power / frame.length) / 32768;
    const active = rms > this.threshold * (this.player || this.utterance ? 1.8 : 1);
    this.frames.push(frame);
    if (!this.speech) {
      if (this.frames.length > 17) this.frames.shift();
      if (!active) this.threshold = Math.max(0.012, Math.min(0.08, 0.98 * this.threshold + 0.02 * rms * 2.7));
      this.loud = active ? this.loud + 1 : 0;
      if (this.loud < 5) return;
      this.speech = true;
      this.quiet = 0;
      this.interrupt();
      this.status('recording');
    }
    this.quiet = active ? 0 : this.quiet + 1;
    if (this.quiet < 38 && this.frames.length < 2100) return;
    const pcm = new Int16Array(this.frames.length * 320);
    this.frames.forEach((f, i) => pcm.set(f, i * 320));
    this.frames = [];
    this.speech = false;
    this.loud = 0;
    const seq = ++this.incoming;
    const task = this.asTask;
    this.asTask = false;
    this.resetTask();
    this.queue = this.queue.then(() => this.submit(pcm, seq, task));
  }
  private async submit(pcm: Int16Array, seq: number, task: boolean) {
    const signal = this.abort.signal;
    if (signal.aborted) return;
    const request = crypto.randomUUID();
    let prompt = '';
    for (let i = 0; i < 4 && !signal.aborted; i++) {
      try {
        if (!prompt) {
          this.status('transcribing');
          const r = await http.post<{ text: string }>('/speech/recognize', pcm.buffer, {
            headers: { 'Content-Type': 'audio/x-pcm' },
            signal,
            timeout: 60000,
          });
          prompt = r.data.text.trim();
          if (!prompt) {
            this.status('listening');
            return;
          }
        }
        await http.post(
          this.url + '/messages',
          { request, kind: task ? 'task' : 'chat', prompt, callId: this.id },
          { signal, timeout: 12000 },
        );
        if (seq === this.incoming && !this.speech && !signal.aborted) {
          this.current = request;
          this.consumed = 0;
          this.status('thinking');
        }
        await this.refresh();
        return;
      } catch (e) {
        if (signal.aborted) return;
        const code = isAxiosError(e) ? e.response?.status : undefined;
        if (i === 3 || (code && code < 500)) {
          this.status(code === 422 ? 'listening' : prompt ? 'workError' : 'speechError');
          return;
        }
        this.status('reconnecting');
        await new Promise((resolve) => setTimeout(resolve, 1000 * 2 ** i));
      }
    }
  }
  update(messages: PodMessage[]) {
    const m = messages.find((x) => x.request === this.current);
    if (!m || this.abort.signal.aborted) return;
    if (!['queued', 'running', 'done'].includes(m.state)) {
      this.current = '';
      this.status('workError');
      return;
    }
    if (this.silent) {
      this.consumed = m.answer?.length ?? 0;
      if (m.state === 'done') {
        this.current = '';
        this.status('listening');
      }
      return;
    }
    const rest = (m.answer ?? '').slice(this.consumed);
    const end =
      m.state === 'done'
        ? rest.length
        : Math.max(
            rest.lastIndexOf('. '),
            rest.lastIndexOf('? '),
            rest.lastIndexOf('! '),
            rest.lastIndexOf('\n'),
          ) + 1;
    if (!end) return;
    const text = rest
      .slice(0, end)
      .replace(/[`*_#]/g, '')
      .trim();
    this.consumed += end;
    const token = this.output;
    for (const part of text.match(/[\s\S]{1,950}(?:\s|$)|[\s\S]{1,950}/g) ?? []) {
      this.synth = this.synth.then(async () => {
        if (token !== this.output) return;
        try {
          this.status('speaking');
          await this.play(part, token);
          if (token === this.output) this.status('listening');
        } catch {
          if (token === this.output) this.status('speakerError');
        }
      });
    }
  }
  private async play(text: string, token: number) {
    const language = /[а-яё]/i.test(text) ? 'ru' : this.language.split('-')[0];
    const voice = window.speechSynthesis
      ?.getVoices()
      .find((v) => v.localService && v.lang.startsWith(language));
    if (voice) {
      await new Promise<void>((resolve, reject) => {
        const u = new SpeechSynthesisUtterance(text);
        this.utterance = u;
        u.voice = voice;
        u.lang = voice.lang;
        u.onend = () => {
          if (this.utterance === u) this.utterance = undefined;
          resolve();
        };
        u.onerror = reject;
        window.speechSynthesis.speak(u);
      });
      return;
    }
    const r = await http.post<ArrayBuffer>(
      '/speech/synthesize',
      { text },
      { responseType: 'arraybuffer', signal: this.abort.signal },
    );
    if (token !== this.output) return;
    const buffer = await this.context.decodeAudioData(r.data);
    if (token !== this.output) return;
    const source = this.context.createBufferSource();
    this.player = source;
    source.buffer = buffer;
    source.connect(this.context.destination);
    await new Promise<void>((resolve) => {
      source.onended = () => {
        if (this.player === source) this.player = undefined;
        resolve();
      };
      source.start();
    });
  }
}

export function usePodCall(
  url: string,
  language: string,
  messages: PodMessage[] | undefined,
  refresh: () => Promise<void>,
) {
  const session = useRef<VoiceSession>();
  const [active, setActive] = useState(false);
  const [status, setStatus] = useState<Status>('connecting');
  const [silent, setSilent] = useState(false);
  const [muted, setMuted] = useState(false);
  const [task, setTask] = useState(false);
  const [duration, setDuration] = useState(0);
  function end() {
    session.current?.stop();
    session.current = undefined;
    setActive(false);
    setMuted(false);
    setSilent(false);
    setTask(false);
  }
  async function start() {
    if (session.current) return;
    setDuration(0);
    setActive(true);
    setStatus('connecting');
    let s: VoiceSession | undefined;
    try {
      s = new VoiceSession(
        url,
        language,
        (x) => {
          if (session.current === s) setStatus(x);
        },
        refresh,
        () => setTask(false),
      );
      session.current = s;
      await s.start();
    } catch {
      if (session.current !== s) return;
      s?.stop();
      setStatus('micError');
    }
  }
  useEffect(() => {
    session.current?.update(messages ?? []);
  }, [messages]);
  useEffect(() => {
    if (!active) return;
    const tick = setInterval(() => {
      if (session.current) setDuration(Math.floor((Date.now() - session.current.started) / 1000));
    }, 1000);
    return () => clearInterval(tick);
  }, [active]);
  useEffect(() => {
    window.addEventListener('pagehide', end);
    return () => {
      window.removeEventListener('pagehide', end);
      session.current?.stop();
      session.current = undefined;
    };
  }, []);
  return {
    active,
    status,
    duration,
    muted,
    task,
    start,
    end,
    mute: () => {
      session.current?.mute(!muted);
      setMuted(!muted);
    },
    silent,
    toggleAudio: () => {
      session.current?.silence(!silent);
      if (!silent && status === 'speaking') setStatus('listening');
      setSilent(!silent);
    },
    toggleTask: () => {
      session.current?.task(!task);
      setTask(!task);
    },
    interrupt: () => {
      session.current?.interrupt();
      setStatus('listening');
    },
  };
}
