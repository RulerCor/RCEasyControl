'use strict';

// Windows, Node.js 18.2+ and a test build beside RCEasyControl.Capture.dll.
// From the project directory:
//   ./build.ps1 -TestMain Integration -TestSources tests/Integration.cs
//   node tests/run.cjs [path/to/Integration.exe] [--watch] [--require-capture] [--scratch directory]
const assert = require('node:assert/strict');
const { spawn } = require('node:child_process');
const { once } = require('node:events');
const { accessSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } = require('node:fs');
const http = require('node:http');
const os = require('node:os');
const path = require('node:path');
const { performance } = require('node:perf_hooks');

const model = 'fixture-model';
const key = 'fixture-bearer-key';
const deadline = 110_000;
const requestLimit = 5 * 1024 * 1024;

function parseArgs(args) {
    const options = {
        exe: path.join(__dirname, '..', 'bin', 'Integration.exe'),
        scratch: os.tmpdir(),
        watch: false,
        requireCapture: false,
    };
    let explicitExe = false;
    for (let index = 0; index < args.length; index++) {
        const arg = args[index];
        if (arg === '--watch') {
            options.watch = true;
        } else if (arg === '--require-capture') {
            options.requireCapture = true;
        } else if (arg === '--scratch') {
            const directory = args[++index];
            assert(directory && !directory.startsWith('--'), '--scratch requires a directory');
            options.scratch = path.resolve(directory);
        } else {
            assert(!arg.startsWith('-') && !explicitExe, 'Unexpected argument: ' + arg);
            options.exe = path.resolve(arg);
            explicitExe = true;
        }
    }
    return options;
}

function assertJpeg(part, responses) {
    assert.equal(part.type, responses ? 'input_image' : 'image_url');
    const url = responses ? part.image_url : part.image_url.url;
    const prefix = 'data:image/jpeg;base64,';
    assert(typeof url === 'string' && url.startsWith(prefix), 'Expected a JPEG data URL');
    const jpeg = Buffer.from(url.slice(prefix.length), 'base64');
    assert(jpeg.length > 128 && jpeg.readUInt16BE(0) === 0xffd8 &&
        jpeg.readUInt16BE(jpeg.length - 2) === 0xffd9, 'Invalid JPEG sent to the model');
}

function envelope(step, responses) {
    const text = JSON.stringify(step);
    if (responses) {
        return {
            id: 'resp_fixture',
            status: 'completed',
            output: [{
                type: 'message',
                role: 'assistant',
                status: 'completed',
                content: [{ type: 'output_text', text }],
            }],
        };
    }
    return {
        id: 'chatcmpl_fixture',
        choices: [{ index: 0, finish_reason: 'stop', message: { role: 'assistant', content: text } }],
    };
}

function createMock(requireCapture, cwd) {
    const scenarios = [
        { task: 'chat-live', city: '南京', responses: false, rounds: 3, picture: requireCapture },
        { task: 'action-denied', city: '成都', responses: true, rounds: 1 },
        { task: 'responses-live', city: '杭州', responses: true, rounds: 3, picture: requireCapture },
        { task: 'responses-dry', city: '无锡', responses: true, rounds: 1 },
        { task: 'chat-invalid', responses: false, rounds: 1, invalid: true },
        { task: 'chat-stall', responses: false, rounds: 1, stall: true },
    ];
    const tokens = new Set();
    let scenarioIndex = 0;
    let round = 0;
    let failure;
    const server = http.createServer({ requestTimeout: 10_000, headersTimeout: 5_000 }, async (req, res) => {
        const started = performance.now();
        try {
            const scenario = scenarios[scenarioIndex];
            assert(scenario, 'Unexpected request after the expected model scenarios');
            const { responses, task, city, picture, rounds, invalid, stall } = scenario;
            const expectedPath = responses ? '/v1/responses' : '/v1/chat/completions';
            assert.equal(req.socket.remoteAddress, '127.0.0.1');
            assert.equal(req.headers.host, '127.0.0.1:' + server.address().port);
            assert.equal(req.method, 'POST');
            assert.equal(req.url, expectedPath);
            assert.equal(req.headers.authorization, 'Bearer ' + key);
            assert.match(req.headers['content-type'], /^application\/json\b/i);

            let length = 0;
            const chunks = [];
            for await (const chunk of req) {
                length += chunk.length;
                assert(length <= requestLimit, 'Model request exceeded the fixture body limit');
                chunks.push(chunk);
            }
            const body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
            assert.equal(body.model, model);
            assert.equal(body.stream, false);
            let message;
            if (responses) {
                assert.equal(body.store, false);
                assert.equal(typeof body.instructions, 'string');
                assert.equal(body.input.length, 1);
                [message] = body.input;
            } else {
                assert.equal(body.messages.length, 2);
                assert.equal(body.messages[0].role, 'system');
                assert.equal(typeof body.messages[0].content, 'string');
                message = body.messages[1];
            }
            assert.equal(message.role, 'user');
            assert.equal(message.content.length, picture ? 2 : 1);
            const [text, image] = message.content;
            assert.equal(text.type, responses ? 'input_text' : 'text');
            if (picture) assertJpeg(image, responses);
            const data = JSON.parse(text.text);
            // A request after refusing sharing, a retry after refusing a write, or a dry-run
            // continuation must fail here even if the panel later displays an acceptable status.
            assert.equal(data.task, task, 'Unexpected task reached the model');
            assert.equal(data.history.length, round);
            if (round >= 1) assert.match(data.history[0], /填写.*目的地/);
            if (round >= 2) assert.match(data.history[1], /查询/);
            const { token, items, truncated } = data.window;
            assert.equal(truncated, false);
            assert.equal(typeof token, 'string');
            assert(token && !tokens.has(token), 'Each model round needs a fresh observation token');
            tokens.add(token);

            const edit = items.filter(item => item.op === 'set' && item.name === '目的地');
            const query = items.filter(item => item.op === 'press' && item.name === '查询');
            assert.equal(edit.length, 1, 'Expected the fixture destination control');
            assert.equal(query.length, 1, 'Expected the fixture query control');
            for (const item of [edit[0], query[0]]) {
                assert(Number.isInteger(item.id) && item.id > 0);
                assert.equal(item.background, true);
            }
            let step;
            if (round === 0) {
                step = { op: 'set', id: edit[0].id, text: city, token };
            } else if (round === 1) {
                assert(!items.some(item => item.name === '已查询 ' + city), 'Query changed before approval');
                step = { op: 'press', id: query[0].id, text: '', token };
            } else {
                assert(items.some(item => item.name === '已查询 ' + city), 'Model did not receive the fresh result');
                step = { op: 'done', id: 0, text: '已验证 ' + city, token };
            }
            const reply = envelope(step, responses);
            if (invalid) reply.choices[0].message.content = '{"op":';
            console.log('MOCK %s %s %d/%d (%d ms)', expectedPath, task, round + 1, rounds,
                Math.round(performance.now() - started));
            if (++round === rounds) {
                scenarioIndex++;
                round = 0;
            }
            res.writeHead(200, { 'content-type': 'application/json; charset=utf-8' });
            if (stall) {
                // The response is deliberately unterminated. The panel's Stop must close it.
                res.once('close', () => {
                    try {
                        writeFileSync(path.join(cwd, 'response-closed'), '');
                    } catch (error) {
                        failure ||= error;
                    }
                });
                res.write('{"choices":');
                writeFileSync(path.join(cwd, 'response-started'), '');
            } else {
                res.end(JSON.stringify(reply));
            }
        } catch (error) {
            failure ||= error;
            if (!res.destroyed && !res.headersSent) {
                res.writeHead(400, { 'content-type': 'application/json' });
                res.end('{"error":"Unexpected integration request"}');
            }
        }
    });
    return {
        server,
        verify(complete) {
            if (failure) throw failure;
            if (!complete) return;
            assert.equal(scenarioIndex, scenarios.length,
                'Missing mock calls in ' + (scenarios[scenarioIndex]?.task || 'the last model scenario'));
            assert.equal(round, 0);
        },
    };
}

async function run() {
    assert.equal(process.platform, 'win32', 'This integration suite requires Windows');
    const options = parseArgs(process.argv.slice(2));
    accessSync(options.exe);
    mkdirSync(options.scratch, { recursive: true });
    const cwd = mkdtempSync(path.join(options.scratch, 'rceasycontrol-uitest-'));
    const mock = createMock(options.requireCapture, cwd);
    const { server } = mock;
    let child;
    let childClosed;
    let timer;
    let interruption;
    function stop(signal) {
        interruption = new Error('Integration interrupted by ' + signal);
        child?.kill();
    }
    const onInterrupt = () => stop('SIGINT');
    const onTerminate = () => stop('SIGTERM');
    process.once('SIGINT', onInterrupt);
    process.once('SIGTERM', onTerminate);
    const overall = performance.now();
    try {
        server.listen(0, '127.0.0.1');
        await once(server, 'listening');
        if (interruption) throw interruption;
        const args = [String(server.address().port)];
        if (options.watch) args.push('--watch');
        if (options.requireCapture) args.push('--require-capture');
        const env = { TEMP: cwd, TMP: cwd };
        for (const name of ['SystemRoot', 'SystemDrive', 'WINDIR']) {
            if (process.env[name]) env[name] = process.env[name];
        }
        child = spawn(options.exe, args, { cwd, env, windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
        child.stdout.pipe(process.stdout, { end: false });
        child.stderr.pipe(process.stderr, { end: false });
        childClosed = new Promise(resolve => {
            let error;
            child.once('error', problem => { error = problem; });
            child.once('close', (code, signal) => resolve({ code, signal, error }));
        });
        timer = setTimeout(() => stop('the 110-second deadline'), deadline);
        const { code, signal, error } = await childClosed;
        if (interruption) throw interruption;
        if (error) throw error;
        assert.equal(signal, null, 'Integration process was terminated');
        // Preserve both product diagnostics and mock validation errors when a bad request
        // also caused the panel scenario to fail.
        mock.verify(code === 0);
        assert.equal(code, 0, 'The panel integration process failed');
        console.log('PASS panel integration (%d ms)', Math.round(performance.now() - overall));
    } finally {
        clearTimeout(timer);
        if (child && child.exitCode === null && child.signalCode === null) child.kill();
        if (childClosed) await childClosed;
        if (server.listening) {
            const closed = new Promise(resolve => server.close(resolve));
            server.closeAllConnections();
            await closed;
        }
        process.off('SIGINT', onInterrupt);
        process.off('SIGTERM', onTerminate);
        rmSync(cwd, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
}

run().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
