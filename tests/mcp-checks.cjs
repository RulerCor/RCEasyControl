'use strict';

// From the project directory: node tests/mcp-checks.cjs [bin/McpHarness.exe]
// --controls-only skips the general fixture's WGC cases. --ocr adds the Windows OCR case.
// --require-batch requires window_batch on builds expected to provide it.
// --delta-exe=<path> adds topology, truncation, revocation and replay checks with DeltaChecks.exe.
// --private-run=<path> starts fixtures on an isolated desktop.
// --image-exe=<path> adds McpPictureChecks.exe. --image-edge makes only that fixture use the screen edge.
// --detail-ocr-only runs just the original-resolution OCR cases; requires --image-exe and --private-run.
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const { accessSync } = require('node:fs');
const path = require('node:path');
const { performance } = require('node:perf_hooks');
const { createInterface } = require('node:readline');

const [executable = 'bin/McpHarness.exe', ...options] = process.argv.slice(2);
const exe = path.resolve(executable);
const optionPath = name => options.find(option => option.startsWith(name + '='))?.slice(name.length + 1);
const deltaExe = optionPath('--delta-exe');
const privateRun = optionPath('--private-run');
const imageExe = optionPath('--image-exe');
const imageEdge = options.includes('--image-edge');
const detailOcrOnly = options.includes('--detail-ocr-only');
const cases = [];
const deadline = 12000;
const responseBytes = new WeakMap();
let batchAvailable = false;

class Harness {
    constructor(args, program = exe) {
        const isolate = privateRun && !(imageEdge && program === imageExe);
        const command = isolate ? path.resolve(privateRun) : path.resolve(program);
        const forwarded = isolate ? [path.resolve(program), ...(args.length ? [args.join(' ')] : [])] :
            detailOcrOnly && imageEdge && program === imageExe ? ['--edge', ...args] : args;
        this.child = spawn(command, forwarded, { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
        this.pending = new Map();
        this.events = [];
        this.stderr = [];
        this.next = 0;
        this.problem = null;
        this.finished = new Promise(resolve => {
            this.child.once('close', (code, signal) => {
                const why = new Error('Harness closed before responding (code ' + code + ', signal ' + signal + ')');
                for (const request of this.pending.values()) request.reject(this.problem || why);
                this.pending.clear();
                resolve({ code, signal });
            });
        });
        this.child.on('error', error => this.fail(error));
        this.child.stdin.on('error', error => this.fail(error));
        const replies = createInterface({ input: this.child.stdout });
        replies.on('line', line => {
            try {
                const reply = JSON.parse(line);
                assert.equal(reply.jsonrpc, '2.0');
                assert.ok(Object.hasOwn(reply, 'id'), 'Response has no id');
                assert.notEqual(Object.hasOwn(reply, 'result'), Object.hasOwn(reply, 'error'));
                const request = this.pending.get(reply.id);
                assert.ok(request, 'Unsolicited or duplicate response id ' + JSON.stringify(reply.id));
                this.pending.delete(reply.id);
                responseBytes.set(reply, Buffer.byteLength(line + '\r\n', 'utf8'));
                request.resolve(reply);
            } catch (error) {
                this.fail(error);
            }
        });
        createInterface({ input: this.child.stderr }).on('line', line => {
            try {
                if (line.startsWith('fixture ')) this.events.push(JSON.parse(line.slice(8)));
                else this.stderr.push(line);
            } catch (error) {
                this.fail(error);
            }
        });
    }

    fail(error) {
        this.problem ||= error;
        for (const request of this.pending.values()) request.reject(this.problem);
        this.pending.clear();
    }

    exchange(id, lines, label) {
        if (this.problem) return Promise.reject(this.problem);
        assert.ok(!this.pending.has(id), 'Test sent a duplicate pending request ID');
        const response = new Promise((resolve, reject) => this.pending.set(id, { resolve, reject }));
        for (const part of lines) this.child.stdin.write(part);
        const exchange = bounded(response, label).finally(() => this.pending.delete(id));
        // A pipelined call can reject before the scenario reaches its await.
        exchange.catch(() => {});
        return exchange;
    }

    rpc(method, params = {}, id = ++this.next) {
        const line = JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n';
        return this.exchange(id, [line], method + ' [' + id + ']');
    }

    call(name, args = {}, id) {
        return this.rpc('tools/call', { name, arguments: args }, id);
    }

    notify(method, params = {}) {
        this.child.stdin.write(JSON.stringify({ jsonrpc: '2.0', method, params }) + '\n');
    }

    count(kind) {
        return this.events.filter(event => event.kind === kind).length;
    }

    async event(kind, after = 0, timeout = deadline) {
        const end = performance.now() + timeout;
        while (performance.now() < end) {
            const event = this.events.slice(after).find(value => value.kind === kind);
            if (event) return event;
            if (this.problem) throw this.problem;
            if (this.child.exitCode !== null) break;
            await new Promise(resolve => setTimeout(resolve, 10));
        }
        throw new Error('No fixture event ' + kind + ' after event index ' + after);
    }

    async close() {
        this.child.stdin.end();
        const exit = await bounded(this.finished, 'harness exit');
        assert.ifError(this.problem);
        assert.equal(exit.signal, null, 'Harness was terminated');
        assert.equal(exit.code, 0, this.stderr[0] || 'Harness exit code');
        assert.equal(this.count('exit'), 1, 'Harness did not complete fixture cleanup');
    }
}

function bounded(promise, label) {
    let timer;
    const timeout = new Promise((_, reject) => {
        timer = setTimeout(() => reject(new Error('Timed out waiting for ' + label)), deadline);
    });
    return Promise.race([promise, timeout]).finally(() => clearTimeout(timer));
}

function scenario(name, args, check, requiresBatch = false, program = exe) {
    cases.push({ name, args, check, requiresBatch, program });
}

function result(reply) {
    assert.ok(Object.hasOwn(reply, 'result'), JSON.stringify(reply.error));
    return reply.result;
}

function protocolError(reply, code) {
    assert.equal(reply.error?.code, code, JSON.stringify(reply.error || reply.result));
}

function tool(reply, expectedError = false, message) {
    const output = result(reply);
    assert.equal(output.content?.[0]?.type, 'text');
    assert.equal(output.isError, expectedError, output.content[0].text.slice(0, 300));
    if (expectedError) assert.equal(output.content.length, 1, 'Rejected tool returned extra content');
    if (message) assert.match(output.content[0].text, message);
    return output.content;
}

function data(reply) {
    return JSON.parse(tool(reply)[0].text);
}

function control(frame, name) {
    const found = frame.items.find(item => item.name === name);
    assert.ok(found, 'Missing practice control ' + name + ' in ' + JSON.stringify(frame.items.map(item => item.name)));
    return found;
}

function step(frame, name, extras = {}) {
    const item = control(frame, name);
    return { id: item.id, op: item.op, ...extras };
}

function act(frame, name, extras = {}) {
    return { token: frame.token, ...step(frame, name, extras) };
}

function batch(frame, text = 'batch practice', extras = {}) {
    return { token: frame.token, steps: [step(frame, 'Practice input', { text }), step(frame, 'Increment')], ...extras };
}

function frame(reply, image = false) {
    const content = tool(reply);
    const view = JSON.parse(content[0].text);
    assert.match(view.token, /^[0-9a-f]{32}$/);
    assert.ok(!Object.hasOwn(view, 'delta') && !Object.hasOwn(view, 'removed_ids'));
    assert.ok(Array.isArray(view.items) && view.controls_total >= view.items.length);
    assert.equal(view.truncated, false);
    assert.equal(view.background_only, true);
    assert.ok(Number.isInteger(view.elapsed_ms) && view.elapsed_ms >= 0);
    assert.equal(content.length, image ? 2 : 1);
    if (image) {
        assert.ok(view.width > 0 && view.height > 0);
        assert.equal(view.point_allowed, true);
        assert.equal(content[1].type, 'image');
        assert.equal(content[1].mimeType, 'image/jpeg');
        const jpeg = Buffer.from(content[1].data, 'base64');
        assert.deepEqual([...jpeg.subarray(0, 3)], [0xff, 0xd8, 0xff]);
        assert.deepEqual([...jpeg.subarray(-2)], [0xff, 0xd9]);
    } else {
        assert.equal(view.width, 0);
        assert.equal(view.height, 0);
        assert.equal(view.point_allowed, false);
    }
    return view;
}

function applyDelta(before, reply) {
    const content = tool(reply);
    assert.equal(content.length, 1);
    const patch = JSON.parse(content[0].text);
    assert.equal(patch.delta, true);
    assert.equal(patch.truncated, false);
    assert.match(patch.token, /^[0-9a-f]{32}$/);
    assert.notEqual(patch.token, before.token);
    const items = new Map(before.items.map(item => [item.id, item]));
    const removed = new Set(patch.removed_ids);
    assert.equal(removed.size, patch.removed_ids.length);
    for (const id of removed) assert.ok(items.delete(id), 'Removal must refer to a previously observed ID');
    const updates = new Set();
    for (const item of patch.items) {
        assert.ok(!updates.has(item.id) && !removed.has(item.id));
        assert.equal(item.rect, null);
        updates.add(item.id);
        items.set(item.id, item);
    }
    assert.equal(items.size, patch.controls_total);
    const view = { ...patch, items: [...items.values()].sort((a, b) => a.id - b.id) };
    return { view, patch };
}

function point(view) {
    const [x, y, width, height] = control(view, 'Increment').rect;
    return { token: view.token, gesture: 'click', x: x + Math.floor(width / 2), y: y + Math.floor(height / 2) };
}

async function share(harness, image = true, ocr = false) {
    assert.deepEqual(data(await harness.call('window_share')),
        { shared: true, background_only: true, image, ocr, point: image });
}

function checkOriginalOcrSchema(tools) {
    for (const { name, inputSchema } of tools) {
        const property = inputSchema.properties.original_ocr;
        assert.equal(property?.type, name === 'window_detail' ? 'boolean' : undefined);
        assert.ok(!inputSchema.required.includes('original_ocr'));
    }
    const detail = tools.find(tool => tool.name === 'window_detail').inputSchema;
    assert.deepEqual(Object.keys(detail.properties).sort(), ['format', 'height', 'ocr', 'original_ocr', 'token', 'width', 'x', 'y']);
}

scenario('stdio, initialization, discovery and unauthorized calls', [], async h => {
    const initialized = result(await h.rpc('initialize', {
        protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'practice-🧪', version: '1' }
    }, 'initialize'));
    assert.deepEqual(initialized.serverInfo, { name: 'RCEasyControl', version: '1.3.0' });
    assert.deepEqual(initialized.capabilities.tools, {});
    assert.equal(initialized.protocolVersion, '2025-06-18');
    h.notify('notifications/initialized');

    const expected = {
        window_share: [], window_status: [], window_stop: [], window_observe: [],
        window_detail: ['token','x','y','width','height'], window_wait_change: ['token'], window_keys: ['token','id','chord'],
        window_act: ['token', 'id', 'op'], window_point: ['token', 'gesture', 'x', 'y'], window_wait: ['text']
    };
    const { tools } = result(await h.rpc('tools/list'));
    batchAvailable = tools.some(tool => tool.name === 'window_batch');
    if (batchAvailable) expected.window_batch = ['token', 'steps'];
    if (options.includes('--require-batch')) assert.ok(batchAvailable, 'window_batch is required but missing');
    assert.deepEqual(tools.map(tool => tool.name).sort(), Object.keys(expected).sort());
    for (const entry of tools) {
        assert.ok(entry.description);
        assert.equal(entry.inputSchema.type, 'object');
        assert.equal(entry.inputSchema.additionalProperties, false);
        assert.deepEqual([...entry.inputSchema.required].sort(), [...expected[entry.name]].sort());
        for (const key of expected[entry.name]) assert.ok(entry.inputSchema.properties[key]);
    }
    const observe = tools.find(entry => entry.name === 'window_observe');
    const actTool = tools.find(entry => entry.name === 'window_act');
    assert.deepEqual(actTool.inputSchema.properties.op.enum, ['set', 'press', 'toggle', 'select', 'range', 'scroll']);
    assert.deepEqual(Object.keys(observe.inputSchema.properties).sort(), ['active_only', 'filter', 'format', 'image', 'ocr', 'since']);
    assert.equal(observe.inputSchema.properties.since.type, 'string');
    checkOriginalOcrSchema(tools);
    for (const entry of tools) {
        const format = entry.inputSchema.properties.format;
        if (['window_observe', 'window_detail', 'window_wait_change'].includes(entry.name)) {
            assert.equal(format?.type, 'string');
            assert.deepEqual(format.enum, ['jpeg', 'jpeg_hd', 'png']);
        } else {
            assert.equal(format, undefined);
        }
    }

    const payload = Buffer.from(JSON.stringify({ jsonrpc: '2.0', id: '练习 🧪', method: 'ping' }) + '\r\n');
    const split = payload.indexOf(Buffer.from('🧪')) + 2;
    assert.deepEqual(result(await h.exchange('练习 🧪', [payload.subarray(0, split), payload.subarray(split)], 'split UTF-8')), {});
    protocolError(await h.exchange(null, ['{\n'], 'malformed JSON'), -32700);
    protocolError(await h.exchange(null, [' '.repeat(65537) + '\n'], 'oversized line'), -32600);
    protocolError(await h.rpc('unknown/method'), -32601);
    protocolError(await h.rpc('tools/call', { name: 'window_status', arguments: [] }), -32602);
    assert.deepEqual(result(await h.rpc('ping')), {});
    assert.deepEqual(data(await h.call('window_status')), { shared: false });
    for (const [name, args] of [
        ['window_observe', { image: true }], ['window_act', { id: 1, token: 'missing', op: 'press' }],
        ['window_point', { token: 'missing', gesture: 'click', x: 0, y: 0 }],
        ['window_wait', { text: 'fixture', timeout_ms: 0 }]
    ]) tool(await h.call(name, args), true, /没有共享窗口/);
    if (batchAvailable) tool(await h.call('window_batch', {
        token: 'missing', steps: [{ id: 1, op: 'press' }, { id: 2, op: 'press' }]
    }), true, /没有共享窗口/);
    assert.equal(h.count('grant') + h.count('report') + h.count('review'), 0);
});

scenario('invalid JSON-RPC method type', [], async h => {
    protocolError(await h.exchange(null, ['{"jsonrpc":"2.0","method":123}\n'], 'wrong method type'), -32600);
});

scenario('well-formed JSON with the wrong request shape returns Invalid Request', [], async h => {
    const codes = [];
    for (const value of [[], 42, 'practice', null]) {
        const reply = await h.exchange(null, [JSON.stringify(value) + '\n'], 'non-object request');
        codes.push(reply.error?.code);
    }
    assert.deepEqual(result(await h.rpc('ping')), {});
    assert.deepEqual(codes, [-32600, -32600, -32600, -32600], 'Parse error is reserved for invalid JSON text');
});

scenario('declined grant', ['--deny-grant'], async h => {
    tool(await h.call('window_share'), true, /未获授权/);
    assert.deepEqual(data(await h.call('window_status')), { shared: false });
    tool(await h.call('window_observe'), true);
    await h.close();
    assert.equal(h.count('grant'), 1);
    assert.equal(h.count('report'), 0);
});

scenario('grant cancellation leaves no permissions', ['--hold-grant'], async h => {
    const grant = h.call('window_share', {}, 'held-grant');
    await h.event('grant');
    tool(await h.call('window_share'), true, /正在执行/);
    assert.deepEqual(data(await h.call('window_status')), { shared: false });
    h.notify('notifications/cancelled', { requestId: 'held-grant', reason: 'practice cancellation' });
    tool(await grant, true, /取消/);
    assert.deepEqual(data(await h.call('window_status')), { shared: false });
    assert.equal(h.count('grant'), 1);
});

scenario('image, OCR, and point permission gates', ['--no-image'], async h => {
    await share(h, false);
    tool(await h.call('window_observe', { image: true }), true, /画面/);
    for (const format of ['jpeg', 'jpeg_hd', 'png']) {
        tool(await h.call('window_observe', { image: true, format }), true, /未允许画面/);
        tool(await h.call('window_detail', { token: 'missing', x: 0, y: 0, width: 2, height: 2, format }), true, /未允许画面/);
        tool(await h.call('window_wait_change', { token: 'missing', timeout_ms: 0, format }), true, /未允许画面/);
    }
    tool(await h.call('window_observe', { ocr: true }), true, /文字识别/);
    const view = frame(await h.call('window_observe'));
    tool(await h.call('window_point', { token: view.token, gesture: 'click', x: 0, y: 0 }), true, /画面授权/);
    if (batchAvailable) {
        const image = frame(await h.call('window_observe'));
        tool(await h.call('window_batch', batch(image, 'batch practice', { image: true })), true, /画面/);
        const ocr = frame(await h.call('window_observe'));
        tool(await h.call('window_batch', batch(ocr, 'batch practice', { ocr: true })), true, /文字识别/);
    }
    await h.close();
    assert.equal(h.count('review'), 0);
});

scenario('image format validation precedes capture', [], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    for (const args of [{ format: 'png' }, { image: false, format: 'jpeg_hd' }, { ocr: true, format: 'jpeg' }])
        tool(await h.call('window_observe', args), true, /format.*画面/);
    for (const format of ['JPEG', '', 'webp', 'jpeg_hd ', 'jpeg\0', null, 92, ['png']]) {
        tool(await h.call('window_observe', { image: true, format }), true, /format/);
        tool(await h.call('window_detail', { token: view.token, x: 0, y: 0, width: 2, height: 2, format }), true, /format/);
        tool(await h.call('window_wait_change', { token: view.token, timeout_ms: 0, format }), true, /format/);
    }
    tool(await h.call('window_act', { ...act(view, 'Increment'), format: 'png' }), true, /未知工具或参数/);
    await h.close();
    assert.equal(h.count('report'), 1);
    assert.equal(h.count('review') + h.count('mutation'), 0);
});

scenario('strict mode rejects an accessibility-only control before confirmation', ['--indirect-fixture'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    const item = control(view, 'Indirect first');
    assert.equal(item.op, 'press');
    assert.equal(item.route, 'unavailable');
    tool(await h.call('window_act', act(view, 'Indirect first')), true, /已按仅后台要求暂停/);
    await h.close();
    assert.equal(h.count('review') + h.count('mutation'), 0);
});

scenario('incremental observe chains and authorizes a retained control', [], async h => {
    await share(h);
    const first = frame(await h.call('window_observe'));
    assert.deepEqual(data(await h.call('window_status')),
        { shared: true, background_only: true, image: true, ocr: false, point: true });
    const stable = applyDelta(first, await h.call('window_observe', { since: first.token }));
    assert.deepEqual(stable.patch.items, []);
    assert.deepEqual(stable.patch.removed_ids, []);
    assert.deepEqual(stable.view.items, first.items);
    const newest = applyDelta(stable.view, await h.call('window_observe', { since: stable.view.token }));
    assert.deepEqual(newest.patch.items, []);
    tool(await h.call('window_act', act(stable.view, 'Increment')), true, /观察已失效/);
    const receipt = frame(await h.call('window_act', act(newest.view, 'Increment')));
    assert.equal(receipt.items.length, receipt.controls_total);
    assert.ok(receipt.items.some(item => item.name.startsWith('Result 1 ')));
    tool(await h.call('window_observe', { since: receipt.token }), true, /省略 since/);
});

scenario('invalid since requests fail closed and require a fresh full read', [], async h => {
    await share(h);
    for (const extras of [{ filter: '' }, { active_only: false }, { image: false }, { ocr: false }, { format: 'png' },
        { typo: true }, { since: null }, { since: '' }, { since: 12 }, { since: 'x'.repeat(65) }]) {
        const view = frame(await h.call('window_observe'));
        const reports = h.count('report');
        tool(await h.call('window_observe', { since: view.token, ...extras }), true);
        tool(await h.call('window_observe', { since: view.token }), true, /省略 since/);
        assert.equal(h.count('report'), reports, 'Rejected delta read the window');
    }

    for (const args of [{ filter: 'Increment' }, { active_only: true }]) {
        const limited = frame(await h.call('window_observe', args));
        assert.ok(limited.items.length < limited.controls_total);
        tool(await h.call('window_observe', { since: limited.token }), true, /省略 since/);
    }
    const explicitFull = frame(await h.call('window_observe', { filter: '', active_only: false, image: false, ocr: false }));
    const delta = applyDelta(explicitFull, await h.call('window_observe', { since: explicitFull.token }));
    tool(await h.call('window_observe', { since: explicitFull.token }), true, /省略 since/);
    tool(await h.call('window_observe', { since: delta.view.token }), true, /省略 since/);

    const before = frame(await h.call('window_observe'));
    const waited = frame(await h.call('window_wait', { text: 'Increment', timeout_ms: 0 }));
    for (const token of [before.token, waited.token]) {
        tool(await h.call('window_observe', { since: token }), true, /省略 since/);
    }
    const oldScope = frame(await h.call('window_observe'));
    tool(await h.call('window_stop'));
    await share(h);
    tool(await h.call('window_observe', { since: oldScope.token }), true, /省略 since/);
    const recovered = frame(await h.call('window_observe'));
    applyDelta(recovered, await h.call('window_observe', { since: recovered.token }));
});

scenario('invalid status and stop arguments leave the grant intact', [], async h => {
    await share(h);
    const status = await h.call('window_status', { unexpected: true });
    const stop = await h.call('window_stop', { unexpected: true });
    const current = data(await h.call('window_status'));
    const accepted = [status, stop].map(reply => reply.result?.isError === false);
    assert.deepEqual({ accepted, shared: current.shared }, { accepted: [false, false], shared: true });
});

scenario('control filters, argument guards, one-use tokens and post-action reread', [], async h => {
    await share(h);
    const filtered = frame(await h.call('window_observe', { active_only: true, filter: 'iNcReM' }));
    assert.deepEqual(filtered.items.map(item => item.name), ['Increment']);
    assert.ok(filtered.controls_total > filtered.items.length);
    const first = frame(await h.call('window_observe'));
    assert.notEqual(first.token, filtered.token);
    const increment = act(first, 'Increment');
    tool(await h.call('window_act', act(filtered, 'Increment')), true, /观察已失效/);
    tool(await h.call('window_act', { ...increment, id: String(increment.id) }), true, /整数/);
    tool(await h.call('window_act', { ...increment, op: 'toggle' }), true, /不匹配/);
    tool(await h.call('window_act', { ...increment, op: 'expand' }), true, /仅支持 RCEasyControl 主程序/);
    tool(await h.call('window_act', { ...increment, op: 'collapse' }), true, /仅支持 RCEasyControl 主程序/);
    tool(await h.call('window_act', { ...increment, text: 'unexpected' }), true, /只有填写/);
    tool(await h.call('window_act', { ...increment, id: control(first, 'Inactive').id }), true, /不匹配/);
    tool(await h.call('window_observe', { active_only: 1 }), true, /布尔值/);
    assert.equal(h.count('review'), 0);
    assert.ok(!JSON.stringify(first).includes('private practice placeholder'));
    assert.equal(control(first, 'Practice input').route, 'background');

    const text = '回归 "练习" 🧪';
    const set = frame(await h.call('window_act', act(first, 'Practice input', { text })));
    assert.notEqual(first.token, set.token);
    assert.ok(!JSON.stringify(set).includes(text), 'Editable value leaked into the control list');
    tool(await h.call('window_act', increment), true, /观察已失效/);
    const press = frame(await h.call('window_act', act(set, 'Increment')));
    assert.notEqual(set.token, press.token);
    assert.equal(press.target_became_foreground, false);
    assert.ok(press.added >= 1 && press.removed >= 1, 'Action response omitted the changed label');
    control(press, 'Result 1 ' + text);
    control(frame(await h.call('window_observe')), 'Result 1 ' + text);
    await h.close();
    assert.equal(h.count('mutation'), 1);
    const reviews = h.events.filter(event => event.kind === 'review');
    assert.deepEqual(reviews.map(event => [event.name, event.token]),
        [['Practice input', first.token], ['Increment', set.token]]);
    assert.ok(reviews[0].message.includes(text), 'Confirmation omitted the exact replacement text');
});

scenario('review denial consumes the token without applying', ['--deny-review'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    const args = act(view, 'Increment');
    tool(await h.call('window_act', args), true, /取消/);
    assert.equal((await h.event('review')).token, view.token);
    tool(await h.call('window_act', args), true, /观察已失效/);
    control(frame(await h.call('window_observe')), 'Ready count 0');
    await h.close();
    assert.equal(h.count('review'), 1);
    assert.equal(h.count('mutation'), 0);
});

scenario('only one active operation, addressed cancellation, and busy responsiveness', ['--hold-review'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    const args = act(view, 'Increment');
    const pending = h.call('window_act', args, 'pending-review');
    await h.event('review');
    const started = performance.now();
    const replies = await Promise.all([
        h.call('window_observe'), h.call('window_act', args), h.call('window_wait', { text: 'Ready' }),
        h.call('window_share'), h.call('window_status'), h.rpc('ping')
    ]);
    console.log('  Busy-path 6 concurrent replies in %s ms', (performance.now() - started).toFixed(2));
    for (const reply of replies.slice(0, 4)) tool(reply, true, /正在执行/);
    assert.equal(data(replies[4]).shared, true);
    assert.deepEqual(result(replies[5]), {});
    h.notify('notifications/cancelled', { requestId: 'different-request' });
    tool(await h.call('window_observe'), true, /正在执行/);
    h.notify('notifications/cancelled', { requestId: 'pending-review' });
    tool(await pending, true, /取消/);
    tool(await h.call('window_act', args), true, /观察已失效/);
    control(frame(await h.call('window_observe')), 'Ready count 0');
    await h.close();
    assert.equal(h.count('review'), 1);
    assert.equal(h.count('mutation'), 0);
});

scenario('wait for text, disappearance, timeout, and stale wait token', [], async h => {
    await share(h);
    const before = frame(await h.call('window_observe'));
    const schedule = frame(await h.call('window_act', act(before, 'Schedule label')));
    const waited = frame(await h.call('window_wait', { text: 'SCHEDULED practice', timeout_ms: 3500 }));
    await h.event('label-changed');
    control(waited, 'Scheduled practice label');
    assert.notEqual(waited.token, schedule.token);
    tool(await h.call('window_act', act(schedule, 'Increment')), true, /观察已失效/);
    control(frame(await h.call('window_wait', { text: 'Waiting baseline', absent: true, timeout_ms: 0 })),
        'Scheduled practice label');
    tool(await h.call('window_wait', { text: 'Scheduled practice', absent: true, timeout_ms: 0 }), true, /仍能看到/);
    const start = performance.now();
    tool(await h.call('window_wait', { text: 'Missing practice label', timeout_ms: 120 }), true, /未找到/);
    assert.ok(performance.now() - start >= 90, 'Wait returned well before its timeout');
    tool(await h.call('window_wait', { text: 'Missing practice label', timeout_ms: 15001 }), true, /超出范围/);
    await h.close();
    assert.equal(h.count('mutation'), 0);
    assert.equal(h.count('review'), 1);
});

scenario('addressed cancellation interrupts a pending text wait', [], async h => {
    await share(h);
    frame(await h.call('window_observe'));
    const id = 7100;
    const waiting = h.call('window_wait', { text: 'Missing practice label', timeout_ms: 15000 }, id);
    tool(await h.call('window_observe'), true, /正在执行/);
    h.notify('notifications/cancelled', { requestId: String(id) });
    tool(await h.call('window_share'), true, /正在执行/);
    h.notify('notifications/cancelled', { requestId: id });
    tool(await waiting, true, /取消/);
    control(frame(await h.call('window_observe')), 'Ready count 0');
});

scenario('cancellation after delivery preserves the outcome or warns against retrying', ['--hold-action-report'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    const afterObserve = h.events.length;
    const pending = h.call('window_act', act(view, 'Increment'), 'committed-action');
    const review = await h.event('review', afterObserve);
    await h.event('report', h.events.indexOf(review) + 1);
    h.notify('notifications/cancelled', { requestId: 'committed-action' });
    const response = await pending;
    assert.ok(frame(await h.call('window_observe')).items.some(item => item.name.startsWith('Result 1 ')));
    await h.close();
    assert.equal(h.count('mutation'), 1);
    if (result(response).isError) tool(response, true, /请勿重复|操作已发出/);
    else assert.ok(frame(response).items.some(item => item.name.startsWith('Result 1 ')));
});

scenario('wait text schema agrees with its 200-character limit', [], async h => {
    await share(h);
    const { tools } = result(await h.rpc('tools/list'));
    const limit = tools.find(tool => tool.name === 'window_wait').inputSchema.properties.text.maxLength;
    frame(await h.call('window_wait', { text: 'x'.repeat(200), absent: true, timeout_ms: 0 }));
    tool(await h.call('window_wait', { text: 'x'.repeat(201), absent: true, timeout_ms: 0 }), true);
    assert.equal(limit, 200, 'window_wait advertises ' + limit + ' characters; runtime first rejects at 201');
});

scenario('stop preempts confirmation, revokes and permits a clean new grant', ['--hold-review'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    const pending = h.call('window_act', act(view, 'Increment'));
    await h.event('review');
    tool(await h.call('window_stop'));
    tool(await pending, true, /取消/);
    assert.deepEqual(await h.event('stop'), { kind: 'stop', hadGrant: true, revoked: true });
    assert.deepEqual(data(await h.call('window_status')), { shared: false });
    tool(await h.call('window_observe'), true, /没有共享窗口/);
    await share(h);
    tool(await h.call('window_act', act(view, 'Increment')), true, /观察已失效/);
    control(frame(await h.call('window_observe')), 'Ready count 0');
    await h.close();
    assert.equal(h.count('mutation'), 0);
});

scenario('stop revokes the grant even while stdout is backpressured', [], async h => {
    await share(h);
    const stdout = h.child.stdout;
    // Detach readline's data consumer so the readable notification cannot restart draining.
    const consumers = stdout.listeners('data');
    for (const consume of consumers) stdout.off('data', consume);
    stdout.pause();
    const readable = once(stdout, 'readable');
    // Under the input character limit, but the UTF-8 response fills the pipe when the client pauses.
    const id = '界'.repeat(64000);
    const observe = h.exchange(id, [JSON.stringify({
        jsonrpc: '2.0', id, method: 'tools/call', params: { name: 'window_observe' }
    }) + '\n'], 'large observation response');
    let stop;
    let revokedBeforeDrain = false;
    try {
        await bounded(readable, 'the paused response to reach stdout');
        assert.notEqual(stdout.readableFlowing, true, 'Paused stdout unexpectedly started draining');
        assert.ok(stdout.readableLength > 0, 'Paused stdout has no buffered reply');
        stop = h.call('window_stop');
        try {
            await h.event('stop', 0, 1000);
            revokedBeforeDrain = true;
        } catch (error) {
            if (h.problem) throw error;
        }
    } finally {
        for (const consume of consumers) stdout.on('data', consume);
        stdout.resume();
    }
    frame(await observe);
    tool(await stop);
    assert.deepEqual(await h.event('stop'), { kind: 'stop', hadGrant: true, revoked: true });
    assert.ok(revokedBeforeDrain, 'The grant was revoked only after draining the paused stdout response');
});

scenario('stdin EOF revokes the grant and exits with a pending review', ['--hold-review'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    const pending = h.call('window_act', act(view, 'Increment')).then(() => null, error => error);
    await h.event('review');
    await h.close();
    assert.match((await pending)?.message || '', /closed before responding/);
    assert.deepEqual(await h.event('stop'), { kind: 'stop', hadGrant: true, revoked: true });
    assert.equal(h.count('mutation'), 0);
});

scenario('fixture window exit during review rejects the action and clears shared status', ['--close-on-review'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    tool(await h.call('window_act', act(view, 'Increment')), true, /窗口已关闭/);
    tool(await h.call('window_observe'), true, /窗口已关闭/);
    assert.deepEqual(data(await h.call('window_status')), { shared: false });
    tool(await h.call('window_observe'), true, /没有共享窗口/);
    tool(await h.call('window_stop'));
    await h.close();
    assert.equal(h.count('mutation'), 0);
});

function pictureReply(reply, format, originalOcr = false) {
    const [summary, picture, ...extra] = tool(reply);
    assert.equal(extra.length, originalOcr ? 1 : 0);
    if (originalOcr) {
        assert.equal(extra[0].type, 'text');
        assert.match(extra[0].text, /window_observe.*重新观察/);
    }
    assert.equal(picture?.type, 'image');
    assert.ok(responseBytes.get(reply) - 2 <= 8000000, 'MCP image exceeded the line budget');
    const view = JSON.parse(summary.text);
    const bytes = Buffer.from(picture.data, 'base64');
    assert.ok(bytes.length > 0 && bytes.length <= 5 * 1024 * 1024);
    assert.ok(bytes.toString('base64') === picture.data, 'Image data is not canonical base64');
    let dimensions, quantization;
    if (format === 'png') {
        assert.equal(picture.mimeType, 'image/png');
        assert.deepEqual([...bytes.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10]);
        assert.equal(bytes.toString('ascii', 12, 16), 'IHDR');
        assert.equal(bytes.toString('ascii', bytes.length - 8, bytes.length - 4), 'IEND');
        dimensions = [bytes.readUInt32BE(16), bytes.readUInt32BE(20)];
    } else {
        assert.equal(picture.mimeType, 'image/jpeg');
        assert.equal(bytes.readUInt16BE(0), 0xffd8);
        assert.equal(bytes.readUInt16BE(bytes.length - 2), 0xffd9);
        quantization = [];
        for (let offset = 2; offset < bytes.length; ) {
            assert.equal(bytes[offset], 0xff);
            const marker = bytes[offset + 1];
            if (marker === 0xda) break;
            const length = bytes.readUInt16BE(offset + 2);
            assert.ok(length >= 2 && offset + 2 + length <= bytes.length);
            if (marker === 0xdb) quantization.push(...bytes.subarray(offset + 4, offset + 2 + length));
            if ([0xc0, 0xc1, 0xc2].includes(marker))
                dimensions = [bytes.readUInt16BE(offset + 7), bytes.readUInt16BE(offset + 5)];
            offset += 2 + length;
        }
        assert.ok(quantization.length > 0, 'JPEG did not contain quantization tables');
    }
    assert.ok(view.width > 0 && view.height > 0);
    assert.deepEqual(dimensions, [view.width, view.height]);
    if (originalOcr) {
        assert.equal(view.token, null);
        assert.equal(view.point_allowed, false);
    } else {
        assert.match(view.token, /^[0-9a-f]{32}$/);
    }
    return { view, quantization };
}

if (imageExe) scenario('authorized observe, crop, visual change and revoke in all image encodings', imageEdge ? ['--edge'] : [], async h => {
    assert.deepEqual(data(await h.call('window_share')),
        { shared: true, background_only: true, image: true, ocr: false, point: false });
    const region = { x: 18, y: 16, width: 100, height: 72 };
    const tables = new Map();
    let latest;
    for (const format of [undefined, 'jpeg', 'jpeg_hd', 'png']) {
        const args = format === undefined ? {} : { format };
        const full = await h.call('window_observe', { image: true, ...args });
        const observed = pictureReply(full, format);
        assert.deepEqual([observed.view.width, observed.view.height], [256, 144]);
        assert.equal(observed.view.source_region, null);
        if (format === undefined) {
            tool(await h.call('window_detail', { ...region, width: 1441, token: observed.view.token }), true, /范围.*width/);
            tool(await h.call('window_wait_change', { token: observed.view.token, x: 18 }), true, /完整.*区域/);
        }
        const cropped = pictureReply(await h.call('window_detail', { token: observed.view.token, ...region, ...args }), format);
        assert.deepEqual(cropped.view.source_region, [18, 16, 100, 72]);
        assert.deepEqual([cropped.view.width, cropped.view.height], [100, 72]);
        assert.equal(cropped.view.point_allowed, false);
        assert.notEqual(cropped.view.token, observed.view.token);
        tool(await h.call('window_wait_change', { token: cropped.view.token, timeout_ms: 0, ...args }), true, /完整窗口画面/);
        const baseline = pictureReply(await h.call('window_observe', { image: true, ...args }), format).view;
        const detection = format === undefined ? {} : region;
        const changed = pictureReply(await h.call('window_wait_change',
            { token: baseline.token, ...detection, timeout_ms: 3000, ...args }), format);
        assert.deepEqual([changed.view.width, changed.view.height], [baseline.width, baseline.height]);
        assert.equal(changed.view.source_region, null);
        assert.notEqual(changed.view.token, baseline.token);
        assert.deepEqual(changed.view.changed_region, [34, 27, 60, 40]);
        assert.equal(changed.view.changed_pixels, 60 * 40);
        if (format !== 'png') {
            tables.set(format, observed.quantization);
            assert.deepEqual(cropped.quantization, observed.quantization);
            assert.deepEqual(changed.quantization, observed.quantization);
        }
        latest = changed.view;
    }
    assert.deepEqual(tables.get(undefined), tables.get('jpeg'));
    assert.notDeepEqual(tables.get(undefined), tables.get('jpeg_hd'));

    const pending = h.call('window_wait_change', {
        token: latest.token, x: 0, y: 0, width: 16, height: 16, timeout_ms: 8000, format: 'png'
    });
    tool(await h.call('window_observe'), true, /正在执行/);
    tool(await h.call('window_stop'));
    tool(await pending, true, /取消/);
    assert.deepEqual(data(await h.call('window_status')), { shared: false });
    tool(await h.call('window_observe', { image: true, format: 'jpeg_hd' }), true, /没有共享窗口/);
    tool(await h.call('window_detail', { token: latest.token, ...region, format: 'png' }), true, /没有共享窗口/);
    tool(await h.call('window_wait_change', { token: latest.token, format: 'jpeg' }), true, /没有共享窗口/);
    assert.equal(data(await h.call('window_share')).image, true);
    tool(await h.call('window_detail', { token: latest.token, ...region, format: 'png' }), true, /观察已失效/);
    tool(await h.call('window_wait_change', { token: latest.token, format: 'jpeg_hd' }), true, /观察已失效/);
    tool(await h.call('window_stop'));
}, false, imageExe);

if (!options.includes('--controls-only')) {
    scenario('detail, transition, and restricted keyboard tools', [], async h => {
        await share(h);
        let first = frame(await h.call('window_observe', { image: true }), true);
        tool(await h.call('window_wait_change', { token:first.token, x:1, y:2 }), true, /区域/);
        first = frame(await h.call('window_observe', { image: true }), true);
        const part = tool(await h.call('window_detail', { token:first.token, x:8, y:8, width:120, height:64 }));
        const crop = JSON.parse(part[0].text);
        assert.equal(part[1].type, 'image');
        assert.deepEqual(crop.source_region, [8,8,120,64]);
        assert.equal(crop.point_allowed, false);
        tool(await h.call('window_point',{ token:crop.token, gesture:'click',x:10,y:10 }),true,/画面/);
        const state = frame(await h.call('window_observe'));
        tool(await h.call('window_keys', { token:state.token, id:control(state,'Practice input').id, chord:'Alt+F4' }),true);
        assert.equal(h.count('mutation'),0);
        assert.equal(h.count('review'),0);
        await h.close();
    });
    scenario('picture reread, coordinate bounds and image after control action', [], async h => {
        await share(h);
        const started = performance.now();
        const first = frame(await h.call('window_observe', { image: true }), true);
        tool(await h.call('window_observe', { since: first.token }), true, /省略 since/);
        console.log('  First JPEG round trip: %s ms', (performance.now() - started).toFixed(2));
        const again = frame(await h.call('window_observe', { image: true }), true);
        assert.notEqual(first.token, again.token);
        tool(await h.call('window_point', point(first)), true, /观察已失效/);
        tool(await h.call('window_point', { ...point(again), x: again.width }), true, /坐标超出截图/);
        assert.equal(h.count('review'), 0);
        const before = frame(await h.call('window_observe', { image: true }), true);
        const input = frame(await h.call('window_act', act(before, 'Practice input', { text: 'JPEG practice', image: true })), true);
        const after = frame(await h.call('window_act', act(input, 'Increment', { image: true })), true);
        assert.notEqual(input.token, after.token);
        control(after, 'Result 1 JPEG practice');
        const controls = frame(await h.call('window_observe'));
        tool(await h.call('window_point', { ...point(after), token: controls.token }), true, /画面授权/);
        await h.close();
        assert.equal(h.count('mutation'), 1);
    });

    scenario('point review with a fresh image and refusal without delivery', ['--deny-review'], async h => {
        await share(h);
        const view = frame(await h.call('window_observe', { image: true }), true);
        tool(await h.call('window_point', point(view)), true, /取消/);
        const review = await h.event('review');
        assert.equal(review.gesture, 'click');
        assert.equal(review.token, view.token);
        await h.close();
        assert.equal(h.count('mutation'), 0);
    });

    scenario('confirmed point lands on the practice button and returns a fresh frame', [], async h => {
        await share(h);
        const view = frame(await h.call('window_observe', { image: true }), true);
        const after = frame(await h.call('window_point', { ...point(view), image: true }), true);
        assert.notEqual(after.token, view.token);
        assert.ok(after.items.some(item => item.name.startsWith('Result 1 ')));
        await h.close();
        assert.equal(h.count('review'), 1);
        assert.deepEqual(h.events.filter(event => event.kind === 'mutation').map(event => event.control), ['Increment']);
    });

    if (options.includes('--ocr')) scenario('OCR-only token cannot authorize a point action', ['--ocr', '--deny-review'], async h => {
        await share(h, true, true);
        // Retain button coordinates only as fixture geometry. The new token did not expose a JPEG.
        const image = frame(await h.call('window_observe', { image: true }), true);
        const ocr = tool(await h.call('window_observe', { ocr: true }));
        assert.equal(ocr.length, 1);
        const summary = JSON.parse(ocr[0].text);
        assert.equal(summary.point_allowed, false);
        assert.notEqual(summary.token, image.token);
        tool(await h.call('window_observe', { since: summary.token }), true, /省略 since/);
        const rejected = await h.call('window_point', { ...point(image), token: summary.token });
        tool(rejected, true);
        await h.close();
        assert.equal(h.count('review'), 0, 'OCR-only token reached point confirmation');
    });
}

scenario('batch advertises the wire shape and two-to-twelve limit', [], async h => {
    const { tools } = result(await h.rpc('tools/list'));
    const { properties } = tools.find(entry => entry.name === 'window_batch').inputSchema;
    assert.deepEqual(Object.keys(properties).sort(), ['image', 'ocr', 'steps', 'token']);
    assert.equal(properties.image.type, 'boolean');
    assert.equal(properties.ocr.type, 'boolean');
    assert.equal(properties.token.type, 'string');
    const schema = properties.steps;
    assert.equal(schema.type, 'array');
    assert.equal(schema.minItems, 2);
    assert.equal(schema.maxItems, 12);
    assert.equal(schema.items.type, 'object');
    assert.deepEqual([...schema.items.required].sort(), ['id', 'op']);
    assert.deepEqual(Object.keys(schema.items.properties).sort(), ['id', 'op', 'text']);
    assert.equal(schema.items.additionalProperties, false);
}, true);

scenario('batch uses one exact approval and returns fresh observations', [], async h => {
    await share(h);
    const old = frame(await h.call('window_observe'));
    const current = frame(await h.call('window_observe'));
    tool(await h.call('window_batch', batch(old)), true);
    const includeImage = !options.includes('--controls-only');
    const after = frame(await h.call('window_batch', batch(current, '批量练习', { image: includeImage })), includeImage);
    control(after, 'Result 1 批量练习');
    assert.notEqual(after.token, current.token);
    tool(await h.call('window_batch', batch(current)), true);
    control(frame(await h.call('window_observe')), 'Result 1 批量练习');
    await h.close();
    const reviews = h.events.filter(event => event.kind === 'review');
    assert.equal(reviews.length, 1);
    const message = reviews[0].message;
    assert.ok(message.includes('Practice input') && message.includes('Increment') && message.includes('批量练习'));
    assert.ok(message.indexOf('Practice input') < message.indexOf('Increment'), 'Approval preview changed the action order');
    assert.equal(h.count('mutation'), 1);
}, true);

scenario('batch rejects malformed steps, repeated controls and a risk-labelled control', ['--publish-label', '--deny-review'], async h => {
    await share(h);
    const checks = [
        view => ({ ...batch(view), steps: [step(view, 'Increment')] }),
        view => ({ ...batch(view), steps: [] }),
        view => ({ ...batch(view), steps: [step(view, 'Increment'), null] }),
        view => ({ ...batch(view), steps: [step(view, 'Increment'), { id: 1 }] }),
        view => ({ ...batch(view), steps: [step(view, 'Increment'), step(view, 'Practice input', { text: 'test', extra: 1 })] }),
        view => ({ ...batch(view), steps: [step(view, 'Increment'), step(view, 'Increment')] }),
        view => ({ ...batch(view), steps: [step(view, 'Increment'), step(view, 'Publish sample')] })
    ];
    for (const make of checks) {
        const view = frame(await h.call('window_observe'));
        tool(await h.call('window_batch', make(view)), true);
    }
    await h.close();
    assert.equal(h.count('review'), 0);
    assert.equal(h.count('mutation') + h.count('input-changed'), 0);
}, true);

scenario('batch rejects non-direct controls before showing a review', ['--indirect-fixture', '--deny-review'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    for (const label of ['Indirect first', 'Indirect second']) {
        const item = control(view, label);
        assert.equal(item.op, 'press');
        assert.equal(item.route, 'unavailable');
    }
    tool(await h.call('window_batch', {
        token: view.token, steps: [step(view, 'Indirect first'), step(view, 'Indirect second')]
    }), true);
    await h.close();
    assert.equal(h.count('review') + h.count('mutation'), 0);
}, true);

scenario('batch admits twelve distinct controls and rejects thirteen', ['--batch-many'], async h => {
    await share(h);
    const labels = Array.from({ length: 13 }, (_, i) => 'Batch ' + String(i + 1).padStart(2, '0'));
    const view = frame(await h.call('window_observe'));
    tool(await h.call('window_batch', { token: view.token, steps: labels.map(label => step(view, label)) }), true);
    const fresh = frame(await h.call('window_observe'));
    const after = frame(await h.call('window_batch', {
        token: fresh.token, steps: labels.slice(0, 12).map(label => step(fresh, label))
    }));
    assert.ok(after.items.some(item => item.name.startsWith('Result 12 ')));
    await h.close();
    assert.equal(h.count('review'), 1);
    assert.deepEqual(h.events.filter(event => event.kind === 'mutation').map(event => event.control), labels.slice(0, 12));
}, true);

scenario('batch refusal consumes the authorization token without applying any step', ['--deny-review'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    tool(await h.call('window_batch', batch(view)), true, /取消/);
    tool(await h.call('window_batch', batch(view)), true);
    control(frame(await h.call('window_observe')), 'Ready count 0');
    await h.close();
    assert.equal(h.count('review'), 1);
    assert.equal(h.count('mutation') + h.count('input-changed'), 0);
}, true);

scenario('batch holds the operation slot and applies nothing on cancellation or revoke', ['--hold-review'], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    const pending = h.call('window_batch', batch(view), 'first-batch');
    await h.event('review');
    tool(await h.call('window_batch', batch(view)), true, /正在执行/);
    tool(await h.call('window_act', act(view, 'Increment')), true, /正在执行/);
    assert.equal(data(await h.call('window_status')).shared, true);
    h.notify('notifications/cancelled', { requestId: 'first-batch' });
    tool(await pending, true, /取消/);
    assert.equal(data(await h.call('window_status')).shared, true);
    const fresh = frame(await h.call('window_observe'));
    const beforeReview = h.events.length;
    const revoked = h.call('window_batch', batch(fresh));
    await h.event('review', beforeReview);
    tool(await h.call('window_stop'));
    tool(await revoked, true, /取消/);
    assert.deepEqual(data(await h.call('window_status')), { shared: false });
    await h.close();
    assert.equal(h.count('review'), 2);
    assert.equal(h.count('mutation') + h.count('input-changed'), 0);
}, true);

scenario('batch revalidates identity after an earlier step changes the next control', [], async h => {
    await share(h);
    const view = frame(await h.call('window_observe'));
    tool(await h.call('window_batch', batch(view, 'rename practice control')), true, /已核查 1 步.*切勿重复提交/);
    const after = frame(await h.call('window_observe'));
    control(after, 'Renamed counter');
    control(after, 'Ready count 0');
    await h.close();
    assert.equal(h.count('review'), 1);
    assert.equal(h.count('input-changed'), 1);
    assert.equal(h.count('mutation'), 0);
}, true);

scenario('runbook grammar, dry run, exact approvals and batch revalidation', ['--runbook'], async h => {
    await h.close();
    assert.equal(h.count('runbook-checked'), 1);
});

scenario('runbook publish-labelled control needs individual approval', ['--runbook-risk'], async h => {
    await h.close();
    assert.equal(h.count('runbook-risk-checked'), 1);
});

scenario('session token expiry and overlapping local confirmation', ['--session-race'], async h => {
    await h.close();
    assert.equal(h.count('session-checked'), 1);
});

if (deltaExe) {
    for (const mode of ['steady', 'updates', 'structure']) {
        scenario('model replay with ' + mode + ' control observations', [mode], async h => {
            const reference = new Harness([mode], deltaExe);
            try {
                await Promise.all([share(h, false), share(reference, false)]);
                let view;
                let full;
                let fullBytes = 0;
                let replayBytes = 0;
                let firstActionId;
                const reads = 9;
                for (let read = 0; read < reads; read++) {
                    const [fullReply, replayReply] = await Promise.all([
                        reference.call('window_observe'),
                        h.call('window_observe', read ? { since: view.token } : {})
                    ]);
                    full = frame(fullReply);
                    fullBytes += responseBytes.get(fullReply);
                    replayBytes += responseBytes.get(replayReply);
                    if (!read) {
                        view = frame(replayReply);
                        firstActionId = control(view, 'Apply practice change').id;
                    } else {
                        const { view: next, patch } = applyDelta(view, replayReply);
                        if (mode === 'steady') assert.deepEqual(patch.items, []);
                        if (mode === 'updates') {
                            assert.deepEqual(patch.items.map(item => item.name), ['Revision ' + read]);
                            assert.deepEqual(patch.removed_ids, []);
                        }
                        if (mode === 'structure' && read === 1) {
                            assert.notEqual(control(next, 'Apply practice change').id, firstActionId);
                            assert.ok(patch.items.some(item => item.name === 'Apply practice change'));
                        }
                        if (mode === 'structure' && read === 2) {
                            assert.deepEqual(patch.items.map(item => item.name), ['New practice row']);
                        }
                        if (mode === 'structure' && read === 3) {
                            assert.deepEqual(patch.removed_ids, [control(view, 'New practice row').id]);
                            assert.deepEqual(patch.items, []);
                            assert.ok(!tool(replayReply)[0].text.includes('New practice row'), 'Patch included an old label');
                        }
                        view = next;
                    }
                    assert.deepEqual(view.items, full.items, 'Replay diverged at observation ' + read);
                    assert.equal(view.controls_total, full.controls_total);
                }
                // The replay client chooses the action with its reconstructed current ID.
                const [direct, replay] = await Promise.all([
                    reference.call('window_act', act(full, 'Apply practice change')),
                    h.call('window_act', act(view, 'Apply practice change'))
                ]);
                const receipt = frame(replay);
                control(receipt, 'Practice change applied');
                assert.deepEqual(receipt.items, frame(direct).items);
                assert.ok(replayBytes < fullBytes);
                console.log('  %d observations, %d controls, UTF-8 stdio response bytes %d -> %d (-%s%%)',
                    reads, full.controls_total, fullBytes, replayBytes, (100 * (1 - replayBytes / fullBytes)).toFixed(2));
                await reference.close();
            } finally {
                if (reference.child.exitCode === null && reference.child.signalCode === null) reference.child.kill();
                await bounded(reference.finished, 'reference fixture cleanup');
            }
        }, false, deltaExe);
    }

    scenario('a truncated read cannot emit or seed a delta', ['oversized'], async h => {
        await share(h, false);
        const before = frame(await h.call('window_observe'));
        tool(await h.call('window_observe', { since: before.token }), true, /省略 since/);
        tool(await h.call('window_observe', { since: before.token }), true, /省略 since/);
        const limited = data(await h.call('window_observe'));
        assert.equal(limited.truncated, true);
        assert.equal(limited.items.length, 240);
        tool(await h.call('window_observe', { since: limited.token }), true, /省略 since/);
    }, false, deltaExe);

    scenario('grant replacement after the scan suppresses the delta', ['switch'], async h => {
        await share(h, false);
        const before = frame(await h.call('window_observe'));
        tool(await h.call('window_observe', { since: before.token }), true, /共享已取消/);
        tool(await h.call('window_observe', { since: before.token }), true, /省略 since/);
        const current = frame(await h.call('window_observe'));
        applyDelta(current, await h.call('window_observe', { since: current.token }));
    }, false, deltaExe);

    scenario('stop after the scan cancels the delta and revokes its token', ['stop'], async h => {
        await share(h, false);
        const before = frame(await h.call('window_observe'));
        const first = await h.event('report');
        const pending = h.call('window_observe', { since: before.token });
        await h.event('report', h.events.indexOf(first) + 1);
        tool(await h.call('window_stop'));
        tool(await pending, true, /取消/);
        await share(h, false);
        tool(await h.call('window_observe', { since: before.token }), true, /省略 since/);
    }, false, deltaExe);

    scenario('delta uses the Session observation expiry', ['expired'], async h => {
        await share(h, false);
        const before = frame(await h.call('window_observe'));
        tool(await h.call('window_observe', { since: before.token }), true, /观察已失效/);
        const current = frame(await h.call('window_observe'));
        applyDelta(current, await h.call('window_observe', { since: current.token }));
    }, false, deltaExe);
}

async function measure(label, n, operation) {
    const times = [];
    for (let i = 0; i < n; i++) {
        const start = performance.now();
        await operation(i);
        times.push(performance.now() - start);
    }
    times.sort((a, b) => a - b);
    const percentile = p => times[Math.ceil(n * p) - 1].toFixed(2);
    console.log('  %s (%d samples): p50 %s ms, p95 %s ms, max %s ms', label, n, percentile(.50), percentile(.95), percentile(1));
}

scenario('warmed stdio performance', [], async h => {
    await share(h);
    await h.rpc('ping');
    let latest = frame(await h.call('window_observe'));
    latest = frame(await h.call('window_act', act(latest, 'Practice input', { text: 'performance' })));
    await measure('ping', 30, async () => assert.deepEqual(result(await h.rpc('ping')), {}));
    await measure('controls-only observe', 24, async () => {
        latest = frame(await h.call('window_observe'));
    });
    await measure('approved control action + reread', 12, async i => {
        latest = frame(await h.call('window_act', act(latest, 'Increment')));
        control(latest, 'Result ' + (i + 1) + ' performance');
    });
    if (!options.includes('--controls-only')) {
        frame(await h.call('window_observe', { image: true }), true);
        await measure('observe + JPEG', 8, async () => frame(await h.call('window_observe', { image: true }), true));
    }
});

if (detailOcrOnly) {
    cases.length = 0;
    const region = { x: 170, y: 120, width: 1100, height: 450 };
    const originalArgs = { ...region, format: 'png', ocr: true, original_ocr: true };
    const observe = async h => pictureReply(await h.call('window_observe', { image: true, format: 'png' }), 'png').view;
    const read = (h, token, overrides = {}) => h.call('window_detail', { ...originalArgs, token, ...overrides });

    scenario('original OCR requires its advertised grants', ['--no-image'], async h => {
        checkOriginalOcrSchema(result(await h.rpc('tools/list')).tools);
        tool(await read(h, 'missing'), true, /没有共享窗口/);
        await share(h, false);
        tool(await read(h, 'missing'), true, /未允许画面/);
        assert.equal(h.count('report'), 0);
    });

    scenario('original OCR is denied when only picture is granted', [], async h => {
        await share(h);
        tool(await read(h, 'missing'), true, /未允许本机文字识别/);
        assert.equal(h.count('report'), 0);
    });

    scenario('original OCR rejects invalid options and preserves legacy crop replies', ['--original-ocr'], async h => {
        await share(h, true, true);
        const full = await observe(h);
        for (const original_ocr of [null, 0, 1, '', 'true', 'false', [], {}]) {
            tool(await read(h, full.token, { original_ocr }), true, /布尔值 original_ocr/);
        }
        for (const ocr of [undefined, false]) {
            tool(await read(h, full.token, { ocr }), true, /original_ocr.*ocr:true/);
        }
        tool(await read(h, full.token, { ocr: 'true' }), true, /布尔值 ocr/);
        tool(await read(h, full.token, { format: 'raw' }), true, /format/);
        tool(await read(h, full.token, { width: 1441 }), true, /范围.*width/);
        tool(await read(h, full.token, { readOriginalForOcr: true }), true, /未知工具或参数/);
        tool(await h.call('window_observe', { image: true, ocr: true, original_ocr: false }), true, /未知工具或参数/);
        tool(await read(h, null), true, /无效文本参数 token/);

        const implicit = pictureReply(await read(h, full.token, { original_ocr: undefined }), 'png').view;
        const fresh = await observe(h);
        const explicit = pictureReply(await read(h, fresh.token, { original_ocr: false }), 'png').view;
        assert.equal(implicit.point_allowed, false);
        assert.equal(explicit.point_allowed, false);
        assert.deepEqual(implicit.source_region, explicit.source_region);
        assert.deepEqual([implicit.width, implicit.height], [explicit.width, explicit.height]);
        tool(await read(h, explicit.token), true, /完整窗口画面/);
        const bounds = await observe(h);
        tool(await read(h, bounds.token, { x: bounds.width - 1 }), true, /超出窗口画面/);
    }, false, imageExe);

    scenario('original OCR returns mapped text and a preview without an action token', ['--original-ocr'], async h => {
        await share(h, true, true);
        const full = await observe(h);
        assert.equal(full.width, 1440);
        const view = pictureReply(await read(h, full.token), 'png', true).view;
        const left = Math.floor(region.x * 4160 / full.width);
        const top = Math.floor(region.y * 2240 / full.height);
        const width = Math.ceil((region.x + region.width) * 4160 / full.width) - left;
        const height = Math.ceil((region.y + region.height) * 2240 / full.height) - top;
        assert.deepEqual(view.source_region, [left, top, width, height]);
        assert.equal(view.width, 1440);
        assert.ok(Math.abs(view.height - 1440 * height / width) <= 1);
        assert.equal(view.controls_total, full.controls_total);
        assert.deepEqual(view.items.map(item => item.name), full.items.map(item => item.name));
        assert.ok(view.ocr.every(line => line.x >= 0 && line.y >= 0 && line.width > 0 && line.height > 0 &&
            line.x + line.width <= view.width && line.y + line.height <= view.height));
        const recognized = line => line.text.toLowerCase().replace(/[^a-z]/g, '');
        assert.ok(view.ocr.every(line => !recognized(line).includes('outsideregion')));
        const sample = view.ocr.find(line => recognized(line).includes('bluelanternready'));
        assert.ok(sample, JSON.stringify(view.ocr));
        assert.ok(Math.abs(sample.x - (2180 - left) * view.width / width) < 16);
        assert.ok(Math.abs(sample.y - (840 - top) * view.height / height) < 16);

        for (const token of [view.token, full.token, '']) {
            const failure = /无效文本参数 token|观察已失效/;
            tool(await read(h, token), true, failure);
            tool(await h.call('window_act', { token, id: 1, op: 'press' }), true, failure);
            tool(await h.call('window_point', { token, gesture: 'click', x: 0, y: 0 }), true, failure);
            tool(await h.call('window_keys', { token, id: 1, chord: 'Home' }), true, failure);
        }
        const fresh = await observe(h);
        assert.notEqual(fresh.token, full.token);
        pictureReply(await read(h, fresh.token, { format: 'jpeg_hd' }), 'jpeg_hd', true);
        assert.equal(h.count('review'), 0);
    }, false, imageExe);

    scenario('original OCR applies the source budget separately from image output limits', ['--original-ocr'], async h => {
        await share(h, true, true);
        let full = await observe(h);
        const area = { x: 0, y: 0, width: 1390, height: full.height };
        tool(await read(h, full.token, { ...area, original_ocr: false }), true, /8388608/);
        const large = pictureReply(await read(h, full.token, area), 'png', true).view;
        assert.deepEqual(large.source_region, [0, 0, 4016, 2240]);
        assert.equal(large.width, 1440);
        full = await observe(h);
        tool(await read(h, full.token, { ...area, width: full.width, height: 50 }), true, /框选更小/);
        full = await observe(h);
        tool(await read(h, full.token, { ...area, width: 1417 }), true, /框选更小/);
    }, false, imageExe);

    scenario('original OCR refuses an expired full observation', ['--original-ocr', '--expire'], async h => {
        await share(h, true, true);
        const full = await observe(h);
        tool(await read(h, full.token), true, /观察已失效/);
    }, false, imageExe);

    scenario('original OCR withholds a result invalidated after capture', ['--original-ocr', '--invalidate'], async h => {
        await share(h, true, true);
        const full = await observe(h);
        tool(await read(h, full.token), true, /局部观察已失效.*window_observe/);
        tool(await read(h, full.token), true, /观察已失效/);
    }, false, imageExe);

    scenario('stopping during original OCR report withholds text, image and token', ['--original-ocr', '--hold'], async h => {
        await share(h, true, true);
        const full = await observe(h);
        const pending = read(h, full.token);
        await h.event('detail-report');
        tool(await h.call('window_stop'));
        tool(await pending, true, /取消/);
        tool(await read(h, full.token), true, /没有共享窗口/);
        await share(h, true, true);
        tool(await read(h, full.token), true, /观察已失效/);
    }, false, imageExe);
}

async function main() {
    const paths = [['--delta-exe', deltaExe], ['--private-run', privateRun], ['--image-exe', imageExe]];
    assert.ok(options.every(option => ['--controls-only', '--ocr', '--require-batch', '--image-edge', '--detail-ocr-only'].includes(option) ||
        paths.some(([name, value]) => value && option === name + '=' + value)), 'Unknown runner option');
    assert.ok(!(options.includes('--controls-only') && options.includes('--ocr')), 'OCR needs image support');
    assert.ok(!imageEdge || imageExe, '--image-edge requires --image-exe');
    if (detailOcrOnly)
        assert.ok(imageExe && privateRun && !options.includes('--controls-only'),
            '--detail-ocr-only requires --image-exe and --private-run. Add --image-edge for the WGC fixture.');
    accessSync(exe);
    for (const [, value] of paths) if (value) accessSync(value);
    let failed = 0;
    let skipped = 0;
    for (const { name, args, check, requiresBatch, program } of cases) {
        if (requiresBatch && !batchAvailable) {
            skipped++;
            continue;
        }
        const harness = new Harness(args, program);
        try {
            await check(harness);
            if (!harness.child.stdin.writableEnded) await harness.close();
            console.log('PASS ' + name);
        } catch (error) {
            failed++;
            const details = harness.stderr.filter(Boolean)[0];
            console.error('FAIL %s\n  %s%s', name, error.message,
                details && !error.message.includes(details) ? '\n  ' + details : '');
        } finally {
            if (harness.child.exitCode === null && harness.child.signalCode === null) harness.child.kill();
            await bounded(harness.finished, 'fixture cleanup');
        }
    }
    const executed = cases.length - skipped;
    const mode = options.includes('--controls-only') ? ' (controls-only general fixture)' : '';
    console.log('%d/%d passed%s', executed - failed, executed, mode);
    if (skipped) console.log('%d batch cases skipped: window_batch was not advertised', skipped);
    if (failed) process.exitCode = 1;
}

main().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
