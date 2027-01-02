// HomePort's speed test: measures the link between this browser and the HomePort server.
// Ping and jitter come from small GETs, download from streaming random bytes, upload from posting random data.
// Each transfer phase runs for a fixed time with a few parallel connections and ignores the first moments, while
// connections are still speeding up. Protocol and endpoints: docs/spec/plugins.md ("SpeedTest").
(() => {
  'use strict';

  const PING_COUNT = 10;
  const DOWNLOAD_STREAMS = 4;
  const UPLOAD_STREAMS = 3;
  const PHASE_MS = 10000;
  const WARMUP_MS = 1500;
  const TICK_MS = 200;
  const DOWNLOAD_CHUNKS = 100; // MiB per download request, the server's maximum
  const UPLOAD_BYTES = 4 * 1024 * 1024;

  // Only one test at a time in this browser: two would share the link and each measure about half of it. The running
  // test holds a Web Lock, which every card and tab of this origin shares; the browser grants it atomically and drops
  // it when the test ends or the tab closes. Without the Web Locks API (old browsers, plain HTTP outside localhost) the
  // fallback is a lock in localStorage that the test renews while it runs; a tab that closes or crashes without
  // releasing it only blocks others until it expires. That one isn't atomic across tabs, so it's best effort.
  const WEB_LOCK_NAME = 'homeport.speedtest';
  const LOCK_KEY = 'homeport.speedtest.running';
  const LOCK_TTL_MS = 30000;
  const LOCK_RENEW_MS = 5000;
  let pageLock = null; // owner id of the test running in this page, also when localStorage isn't available

  function readLock() {
    try {
      const held = JSON.parse(localStorage.getItem(LOCK_KEY) || 'null');
      return held && typeof held.owner === 'string' && Number.isFinite(held.expires) ? held : null;
    } catch {
      return null;
    }
  }

  function writeLock(owner) {
    try {
      localStorage.setItem(LOCK_KEY, JSON.stringify({ owner, expires: Date.now() + LOCK_TTL_MS }));
    } catch {
      // Storage disabled or full: the lock then only covers this page.
    }
  }

  // Returns a release function, or null when another card or tab is testing.
  function acquireLock() {
    if (pageLock) {
      return null;
    }

    const held = readLock();
    if (held && held.expires > Date.now()) {
      return null;
    }

    const owner = `${Date.now().toString(36)}${Math.random().toString(36).slice(2)}`;
    writeLock(owner);
    // Two tabs starting in the same moment: whoever wrote last wins, the other backs off.
    const check = readLock();
    if (check && check.owner !== owner) {
      return null;
    }

    pageLock = owner;
    const renew = setInterval(() => {
      const current = readLock();
      if (!current || current.owner === owner) {
        writeLock(owner);
      }
    }, LOCK_RENEW_MS);
    const release = () => {
      clearInterval(renew);
      window.removeEventListener('pagehide', release);
      if (pageLock === owner) {
        pageLock = null;
      }
      try {
        if (readLock()?.owner === owner) {
          localStorage.removeItem(LOCK_KEY);
        }
      } catch {
        // Nothing to release.
      }
    };
    window.addEventListener('pagehide', release);
    return release;
  }

  // Runs task() while holding the one-test lock. Resolves to false, without running it, when another card or tab holds it.
  function exclusively(task) {
    if (navigator.locks && typeof navigator.locks.request === 'function') {
      return navigator.locks.request(WEB_LOCK_NAME, { ifAvailable: true }, async lock => {
        if (!lock) {
          return false;
        }
        await task();
        return true;
      });
    }

    const release = acquireLock();
    if (!release) {
      return Promise.resolve(false);
    }
    return Promise.resolve().then(task).finally(release).then(() => true);
  }

  // Each [data-speedtest] card gets its own state; data-st-ready makes sure a card is only set up once, even if
  // this script runs again.
  function setup(root) {
    root.dataset.stReady = '';

    const api = root.dataset.api;
    const part = name => root.querySelector(`[data-st="${name}"]`);
    const startButton = part('start');
    let current = null; // the running test: { controller }

    // A fresh query string on every request so nothing in between can answer from a cache.
    const url = path => `${api}/${path}${path.includes('?') ? '&' : '?'}n=${Date.now()}${Math.random().toString(36).slice(2)}`;

    const format = value => (Number.isFinite(value) ? value.toFixed(1) : '-');

    // As the account pages write a time (js/account.js).
    const short = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
    // .NET writes up to seven fractional digits; not every browser parses more than three.
    const localTime = text => {
      const date = new Date(String(text).replace(/(\.\d{3})\d+/, '$1'));
      return Number.isNaN(date.getTime()) ? text : short.format(date);
    };

    function show(name, value) {
      part(name).textContent = value;
    }

    function progress(done) {
      part('progress').value = Math.round(Math.min(Math.max(done, 0), 1) * 100);
    }

    function stopped() {
      return new DOMException('Stopped', 'AbortError');
    }

    // Every request carries this header; the server refuses the bandwidth endpoints without it (another site's page
    // can't add it without a CORS preflight, which HomePort never approves).
    const CLIENT_HEADER = 'X-HomePort-Speedtest';

    async function checkedFetch(path, options = {}) {
      const response = await fetch(url(path), {
        cache: 'no-store',
        credentials: 'same-origin',
        ...options,
        headers: { [CLIENT_HEADER]: '1', ...options.headers },
      });
      if (!response.ok) {
        throw new Error(response.status === 401 ? 'Your session ended; sign in again.' : `The server answered ${response.status}.`);
      }
      return response;
    }

    async function measureIp(signal) {
      const response = await checkedFetch('ip', { signal });
      show('ip', (await response.text()).trim());
    }

    // Sequential round trips. The first one may include setting up the connection, so it only counts when it's alone.
    // Jitter is the mean absolute difference between successive round trips.
    async function measurePing(signal, report) {
      const times = [];
      for (let i = 0; i < PING_COUNT; i++) {
        const started = performance.now();
        const response = await checkedFetch('empty', { signal });
        await response.arrayBuffer();
        times.push(performance.now() - started);
        report((i + 1) / PING_COUNT);
      }

      const samples = times.length > 1 ? times.slice(1) : times;
      const ping = samples.reduce((sum, t) => sum + t, 0) / samples.length;
      let jitter = 0;
      for (let i = 1; i < samples.length; i++) {
        jitter += Math.abs(samples[i] - samples[i - 1]);
      }
      jitter = samples.length > 1 ? jitter / (samples.length - 1) : 0;
      show('ping', format(ping));
      show('jitter', format(jitter));
      return { ping, jitter };
    }

    // Runs `streams` copies of `stream(counter, signal)` for PHASE_MS and reports Mbit/s every tick. A stream adds the
    // bytes it moves to counter.bytes and keeps going until the signal aborts.
    function timedPhase(signal, streams, stream, report) {
      return new Promise((resolve, reject) => {
        const phase = new AbortController();
        const stopPhase = () => phase.abort();
        signal.addEventListener('abort', stopPhase, { once: true });

        const counter = { bytes: 0 };
        let failure = null;
        const running = [];
        for (let i = 0; i < streams; i++) {
          running.push(stream(counter, phase.signal).catch(error => {
            if (!phase.signal.aborted) {
              failure = error;
              phase.abort();
            }
          }));
        }

        const started = performance.now();
        let baseTime = null;
        let baseBytes = 0;
        let speed = 0;
        const timer = setInterval(() => {
          const now = performance.now();
          const elapsed = now - started;
          if (baseTime === null && elapsed >= WARMUP_MS) {
            baseTime = now;
            baseBytes = counter.bytes;
          } else if (baseTime !== null && now > baseTime) {
            speed = ((counter.bytes - baseBytes) * 8) / ((now - baseTime) / 1000) / 1e6;
          }
          report(speed, elapsed / PHASE_MS);

          if (elapsed >= PHASE_MS || phase.signal.aborted) {
            clearInterval(timer);
            phase.abort();
            signal.removeEventListener('abort', stopPhase);
            Promise.allSettled(running).then(() => {
              if (failure) {
                reject(failure);
              } else if (signal.aborted) {
                reject(stopped());
              } else {
                resolve(speed);
              }
            });
          }
        }, TICK_MS);
      });
    }

    async function downloadStream(counter, signal) {
      while (!signal.aborted) {
        const response = await checkedFetch(`garbage?ckSize=${DOWNLOAD_CHUNKS}`, { signal });
        const reader = response.body.getReader();
        for (;;) {
          const { done, value } = await reader.read();
          if (done) {
            break;
          }
          counter.bytes += value.byteLength;
        }
      }
    }

    // Random data so nothing along the way can compress it. crypto.getRandomValues fills at most 64 KiB per call.
    let uploadData = null;
    function randomData() {
      if (!uploadData) {
        const pieces = [];
        for (let size = 0; size < UPLOAD_BYTES; size += 65536) {
          pieces.push(crypto.getRandomValues(new Uint8Array(65536)));
        }
        uploadData = new Blob(pieces);
      }
      return uploadData;
    }

    // XMLHttpRequest because fetch can't report upload progress.
    function uploadStream(counter, signal) {
      return new Promise((resolve, reject) => {
        let request = null;
        signal.addEventListener('abort', () => {
          request?.abort();
          resolve();
        }, { once: true });

        const send = () => {
          if (signal.aborted) {
            resolve();
            return;
          }

          const data = randomData();
          let sent = 0;
          request = new XMLHttpRequest();
          request.upload.onprogress = event => {
            counter.bytes += event.loaded - sent;
            sent = event.loaded;
          };
          request.onload = () => {
            if (request.status < 200 || request.status > 299) {
              reject(new Error(request.status === 401 ? 'Your session ended; sign in again.' : `The server answered ${request.status}.`));
              return;
            }
            counter.bytes += data.size - sent;
            send();
          };
          request.onerror = () => reject(new Error('The upload failed.'));
          request.open('POST', url('empty'));
          request.setRequestHeader(CLIENT_HEADER, '1');
          request.send(data);
        };
        send();
      });
    }

    async function saveResult(result, signal) {
      const response = await checkedFetch('results', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(result),
        signal,
      });
      addHistoryRow(await response.json());
    }

    function cell(text) {
      const td = document.createElement('td');
      td.textContent = text;
      return td;
    }

    function addHistoryRow(row) {
      const tr = document.createElement('tr');
      const when = document.createElement('td');
      const time = document.createElement('time');
      time.dateTime = row.time;
      time.textContent = localTime(row.time);
      when.append(time);
      tr.append(
        when,
        cell(`${format(row.downloadMbps)} Mbit/s`),
        cell(`${format(row.uploadMbps)} Mbit/s`),
        cell(`${format(row.pingMs)} ms`),
        cell(`${format(row.jitterMs)} ms`));
      part('history').prepend(tr);
      part('table').hidden = false;
      part('empty').hidden = true;
    }

    // The test itself; run() holds the one-test lock around it. It reports its own failures in the status line.
    async function test(signal) {
      for (const name of ['download', 'upload', 'ping', 'jitter']) {
        show(name, '-');
      }
      progress(0);

      try {
        show('status', 'Checking your address...');
        await measureIp(signal);

        show('status', 'Measuring ping...');
        const { ping, jitter } = await measurePing(signal, done => progress(done * 0.1));

        show('status', 'Measuring download...');
        const download = await timedPhase(signal, DOWNLOAD_STREAMS, downloadStream, (speed, done) => {
          show('download', format(speed));
          progress(0.1 + Math.min(done, 1) * 0.45);
        });

        show('status', 'Measuring upload...');
        const upload = await timedPhase(signal, UPLOAD_STREAMS, uploadStream, (speed, done) => {
          show('upload', format(speed));
          progress(0.55 + Math.min(done, 1) * 0.45);
        });

        progress(1);
        show('status', 'Saving the result...');
        await saveResult({ downloadMbps: download, uploadMbps: upload, pingMs: ping, jitterMs: jitter }, signal);
        show('status', 'Done.');
      } catch (error) {
        show('status', error.name === 'AbortError' ? 'Stopped.' : `The test failed. ${error.message}`);
      }
    }

    async function run() {
      // Set before waiting for the lock, so a second click stops this attempt instead of starting another.
      const controller = new AbortController();
      current = { controller };
      startButton.textContent = 'Stop';

      try {
        if (!await exclusively(() => test(controller.signal))) {
          show('status', 'A test is already running in this browser. Try again when it has finished.');
        }
      } catch (error) {
        show('status', `The test failed. ${error.message}`);
      } finally {
        current = null;
        startButton.textContent = 'Start';
      }
    }

    startButton.addEventListener('click', () => {
      if (current) {
        current.controller.abort();
      } else {
        run();
      }
    });

    // The server writes UTC; show history times in the browser's time zone.
    for (const time of root.querySelectorAll('time[datetime]')) {
      time.textContent = localTime(time.dateTime);
    }
  }

  for (const card of document.querySelectorAll('[data-speedtest]:not([data-st-ready])')) {
    setup(card);
  }
})();
