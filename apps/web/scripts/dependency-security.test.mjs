import assert from 'node:assert/strict';
import http from 'node:http';
import test from 'node:test';
import { mergeAttributes } from '@tiptap/core';
import katex from 'katex';
import WebSocket from 'faye-websocket';

test('imported editor attributes cannot become inherited executable DOM attributes', () => {
  const imported = JSON.parse('{"__proto__":{"onerror":"untrusted","src":"untrusted"},"aria-label":"diagram"}');
  const attributes = mergeAttributes({ class: 'image' }, imported);
  assert.equal(Object.getPrototypeOf(attributes), Object.prototype);
  assert.equal('onerror' in attributes, false);
  assert.equal('src' in attributes, false);
  assert.equal(attributes['aria-label'], 'diagram');
  assert.equal(attributes.class, 'image');
});

test('math renderer still renders fractions and rejects executable links with trust disabled', () => {
  const options = { trust: false, throwOnError: false, strict: 'ignore' };
  assert.match(katex.renderToString('\\frac{1}{2}', options), /<math/);
  const html = katex.renderToString('\\href{javascript:alert(1)}{link}', options);
  assert.doesNotMatch(html, /href=["']javascript:/i);
});

test('patched WebSocket driver remains compatible with the development server transport', { timeout: 10000 }, async () => {
  const server = http.createServer();
  const sockets = new Set();
  let client;
  server.on('connection', socket => {
    sockets.add(socket);
    socket.once('close', () => sockets.delete(socket));
  });
  server.on('upgrade', (request, socket, head) => {
    const peer = new WebSocket(request, socket, head);
    peer.on('message', event => peer.send(event.data));
  });
  try {
    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(0, '127.0.0.1', resolve);
    });
    await new Promise((resolve, reject) => {
      const deadline = setTimeout(() => reject(new Error('WebSocket echo timed out')), 5000);
      client = new WebSocket.Client(`ws://127.0.0.1:${server.address().port}/`);
      client.on('open', () => client.send('taskforge-dev-transport'));
      client.on('error', () => { clearTimeout(deadline); reject(new Error('WebSocket transport error')); });
      client.on('message', event => {
        clearTimeout(deadline);
        try { assert.equal(event.data, 'taskforge-dev-transport'); resolve(); }
        catch (error) { reject(error); }
      });
    });
  } finally {
    client?.close();
    for (const socket of sockets) socket.destroy();
    await new Promise(resolve => server.close(resolve));
  }
});
