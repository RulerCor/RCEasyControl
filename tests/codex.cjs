'use strict';

const assert = require('node:assert/strict');
const { execFile, spawn } = require('node:child_process');
const { once } = require('node:events');
const fs = require('node:fs');
const net = require('node:net');
const os = require('node:os');
const path = require('node:path');
const { performance } = require('node:perf_hooks');
const { createInterface } = require('node:readline');
const { parseArgs, promisify } = require('node:util');

const run = promisify(execFile);
const serverName = 'rceasycontrol';
const requiredTools = [
    'window_share', 'window_status', 'window_observe', 'window_act',
    'window_point', 'window_wait', 'window_stop', 'window_detail', 'window_wait_change', 'window_keys'
];
const requestTimeout = 20000;
const usage = `Usage: node tests/codex.cjs [--exe <RCEasyControl.exe> | <RCEasyControl.exe>]
                            [--codex <codex.exe>] [--require-batch]

Runs an offline stdio smoke test on Windows with Node.js 20+ and the native
Codex CLI. Use a build of RCEasyControl and a CLI with mcpServer/tool/call.
Defaults to bin/RCEasyControl.exe beside the project sources and codex.exe on
PATH. Use --codex with the native executable path for a shim-based install.
--require-batch checks for window_batch in addition to the original seven tools.`;

function findCodex(explicit) {
    if (explicit) return path.resolve(explicit);
    for (const entry of (process.env.PATH || '').split(path.delimiter)) {
        const dir = entry.replace(/^"|"$/g, '');
        if (!path.isAbsolute(dir)) continue;
        const candidate = path.join(dir, 'codex.exe');
        if (fs.statSync(candidate, { throwIfNoEntry: false })?.isFile()) return candidate;
    }
    throw new Error('codex.exe was not found on PATH. Pass --codex with the native CLI executable path.');
}

function deadline(promise, ms, label) {
    let timer;
    const timeout = new Promise((_, reject) => {
        timer = setTimeout(() => reject(new Error(`Timed out waiting for ${label} (${ms} ms)`)), ms);
    });
    return Promise.race([promise, timeout]).finally(() => clearTimeout(timer));
}

async function withRpc(exe, args, options, label, envelope, check) {
    const child = spawn(exe, args, { ...options, stdio: ['pipe', 'pipe', 'pipe'] });
    const closed = new Promise(resolve => child.once('close', code => resolve(code)));
    let transportError;
    let stderr = '';
    child.on('error', error => { transportError ||= error; });
    child.stdin.on('error', error => { transportError ||= error; });
    child.stderr.setEncoding('utf8').on('data', chunk => { stderr = (stderr + chunk).slice(-4000); });
    const reader = createInterface({ input: child.stdout, crlfDelay: Infinity });
    const lines = reader[Symbol.asyncIterator]();
    let nextId = 0;

    function notify(method, params) {
        child.stdin.write(JSON.stringify({ ...envelope, method, params }) + '\n');
    }

    async function response(id, method) {
        for (;;) {
            const { value, done } = await lines.next();
            if (done) throw transportError || new Error(`${label} closed during ${method}`);
            const message = JSON.parse(value);
            if (message.method && !Object.hasOwn(message, 'id')) continue;
            assert.equal(message.method, undefined, `${label} sent a request during ${method}`);
            assert.equal(message.id, id, `${label} replied with an unexpected ID during ${method}`);
            if (envelope.jsonrpc) assert.equal(message.jsonrpc, envelope.jsonrpc);
            if (message.error) throw new Error(`${method}: ${JSON.stringify(message.error)}`);
            assert.ok(Object.hasOwn(message, 'result'), `${method} response has no result`);
            return message.result;
        }
    }

    async function request(method, params) {
        const id = ++nextId;
        child.stdin.write(JSON.stringify({ ...envelope, id, method, params }) + '\n');
        return deadline(response(id, method), requestTimeout, method);
    }

    let failure;
    try {
        return await check(request, notify);
    } catch (error) {
        failure = error;
        throw error;
    } finally {
        reader.close();
        child.stdout.resume();
        child.stdin.end();
        try {
            const code = await deadline(closed, 4000, `${label} exit`).catch(async error => {
                child.kill();
                await deadline(closed, 4000, `${label} termination`);
                throw error;
            });
            assert.equal(code, 0, transportError?.message || `${label} exited with code ${code}`);
        } catch (error) {
            if (!failure) throw error;
            console.error(error.message);
        }
        if (failure && stderr.trim()) console.error(`${label} stderr:\n${stderr.trim()}`);
    }
}

function checkTools(tools, required, source) {
    assert.ok(Array.isArray(tools), `${source} did not return a tool list`);
    for (const name of required) {
        const matches = tools.filter(tool => tool.name === name);
        assert.equal(matches.length, 1, `${source} must advertise ${name} once`);
        assert.equal(matches[0].inputSchema?.type, 'object', `${source} returned an invalid schema for ${name}`);
    }
}

function checkTextResult(result, tool) {
    assert.ok(result.isError === false || result.isError == null, `${tool} reported an MCP error`);
    assert.equal(result.content?.length, 1, `${tool} must return one text item`);
    assert.equal(result.content[0].type, 'text');
    assert.equal(typeof result.content[0].text, 'string');
    assert.ok(result.content[0].text.trim(), `${tool} returned empty text`);
    return result.content[0].text;
}

async function smokeTest(exe, codex, requireBatch) {
    const start = performance.now();
    const root = fs.mkdtempSync(path.join(fs.realpathSync.native(os.tmpdir()), 'rceasycontrol-codex-'));
    let blockedConnections = 0;
    // This private loopback endpoint owns its port and never forwards a connection.
    const offline = net.createServer(socket => {
        blockedConnections++;
        socket.destroy();
    });
    try {
        function makeDir(name) {
            const dir = path.join(root, name);
            fs.mkdirSync(dir);
            return dir;
        }
        const cwd = makeDir('cwd');
        const home = makeDir('codex-home');
        const profile = makeDir('profile');
        const appData = makeDir('appdata');
        const localAppData = makeDir('local-appdata');
        const tmp = makeDir('tmp');
        const systemRoot = process.env.SystemRoot;
        assert.ok(systemRoot, 'SystemRoot is required');

        const listening = once(offline, 'listening');
        offline.listen(0, '127.0.0.1');
        await listening;
        const endpoint = `http://127.0.0.1:${offline.address().port}`;

        // Allowlist the child environment so credentials and Codex session bindings stay out.
        const env = {
            SystemRoot: systemRoot,
            WINDIR: systemRoot,
            PATH: [path.dirname(codex), path.join(systemRoot, 'System32'), systemRoot].join(path.delimiter),
            CODEX_HOME: home,
            HOME: profile,
            USERPROFILE: profile,
            APPDATA: appData,
            LOCALAPPDATA: localAppData,
            TMP: tmp,
            TEMP: tmp,
            GIT_CONFIG_NOSYSTEM: '1',
            GIT_CONFIG_GLOBAL: 'NUL',
            HTTP_PROXY: endpoint,
            HTTPS_PROXY: endpoint,
            ALL_PROXY: endpoint,
            NO_PROXY: ''
        };
        const options = { cwd, env, windowsHide: true };
        const provider = 'rceasycontrol_offline';
        const model = 'rceasycontrol-smoke-test';
        const overrides = [
            'project_root_markers=[]',
            'cli_auth_credentials_store="file"',
            'mcp_oauth_credentials_store="file"',
            'check_for_update_on_startup=false',
            'analytics.enabled=false',
            'feedback.enabled=false',
            'features.apps=false',
            'features.plugins=false',
            `chatgpt_base_url="${endpoint}/backend-api/"`,
            `openai_base_url="${endpoint}/v1"`,
            `model_provider="${provider}"`,
            `model="${model}"`,
            `model_providers.${provider}.name="Offline smoke test"`,
            `model_providers.${provider}.base_url="${endpoint}/v1"`,
            `model_providers.${provider}.wire_api="responses"`
        ].flatMap(setting => ['-c', setting]);
        async function cli(...args) {
            try {
                const { stdout } = await run(codex, [...overrides, ...args], {
                    ...options, encoding: 'utf8', timeout: requestTimeout, maxBuffer: 1024 * 1024
                });
                return stdout.trim();
            } catch (error) {
                throw new Error(`codex ${args.slice(0, 2).join(' ')} failed: ${error.stderr?.trim() || error.message}`);
            }
        }

        const version = await cli('--version');
        assert.match(version, /^codex-cli \S+/);
        assert.deepEqual(JSON.parse(await cli('mcp', 'list', '--json')), [], 'Expected an empty MCP registry');
        await cli('mcp', 'add', serverName, '--', exe, '--mcp');
        assert.ok(fs.statSync(path.join(home, 'config.toml')).isFile(), 'Registration must be in the isolated CODEX_HOME');
        const registrations = JSON.parse(await cli('mcp', 'list', '--json'));
        assert.deepEqual(registrations.map(entry => entry.name), [serverName]);
        const [{ enabled, transport }] = registrations;
        assert.equal(enabled, true);
        assert.equal(transport.type, 'stdio');
        assert.equal(transport.command, exe);
        assert.deepEqual(transport.args, ['--mcp']);
        assert.ok(transport.cwd == null, 'The registered server must inherit the isolated cwd');
        assert.deepEqual(transport.env || {}, {});
        assert.deepEqual(transport.env_vars || [], []);
        console.log(`PASS registration via ${version}`);

        const required = requireBatch ? [...requiredTools, 'window_batch'] : [...requiredTools];
        await withRpc(exe, ['--mcp'], options, 'RCEasyControl MCP', { jsonrpc: '2.0' }, async (rpc, notify) => {
            const initialized = await rpc('initialize', {
                protocolVersion: '2025-06-18',
                clientInfo: { name: 'rceasycontrol-smoke-test', version: '1' },
                capabilities: {}
            });
            assert.equal(initialized.serverInfo?.name, 'RCEasyControl');
            assert.equal(initialized.protocolVersion, '2025-06-18');
            assert.ok(initialized.capabilities?.tools);
            notify('notifications/initialized');
            const { tools } = await rpc('tools/list');
            if (!requireBatch && Array.isArray(tools) && tools.some(tool => tool.name === 'window_batch')) {
                required.push('window_batch');
            }
            checkTools(tools, required, 'MCP tools/list');
            console.log(`PASS MCP tools/list (${required.length} required tools)`);
        });

        await withRpc(codex, [...overrides, 'app-server', '--stdio'], options, 'Codex app-server', {}, async (rpc, notify) => {
            await rpc('initialize', {
                clientInfo: { name: 'rceasycontrol-smoke-test', version: '1' },
                capabilities: { experimentalApi: true }
            });
            notify('initialized');
            const thread = await rpc('thread/start', {
                cwd, ephemeral: true, approvalPolicy: 'never', sandbox: 'read-only', model, modelProvider: provider
            });
            const threadId = thread.thread?.id;
            assert.equal(typeof threadId, 'string', 'Codex did not create a thread');
            assert.ok(threadId);
            assert.equal(thread.thread.ephemeral, true, 'Codex thread must be ephemeral');
            assert.equal(fs.realpathSync.native(thread.cwd), fs.realpathSync.native(cwd), 'Codex thread must use the isolated cwd');
            assert.equal(thread.modelProvider, provider, 'Codex thread must use the offline model provider');
            const { data } = await rpc('mcpServerStatus/list', { serverName, threadId });
            assert.deepEqual(data.map(entry => entry.name), [serverName]);
            assert.ifError(data[0].toolsError);
            checkTools(Object.values(data[0].tools), required, 'Codex MCP discovery');
            console.log('PASS Codex MCP discovery');

            async function call(tool) {
                return checkTextResult(await rpc('mcpServer/tool/call', {
                    threadId, server: serverName, tool, arguments: {}
                }), tool);
            }
            const callStart = performance.now();
            assert.deepEqual(JSON.parse(await call('window_status')), { shared: false });
            console.log(`PASS window_status via Codex (${(performance.now() - callStart).toFixed(0)} ms)`);
            await call('window_stop');
            assert.deepEqual(JSON.parse(await call('window_status')), { shared: false });
            console.log('PASS window_stop on an idle session');
        });
        assert.equal(blockedConnections, 0, 'Codex attempted a network connection; the loopback endpoint blocked it');
    } finally {
        offline.close();
        fs.rmSync(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    }
    console.log(`PASS offline Codex smoke test (${(performance.now() - start).toFixed(0)} ms total)`);
}

async function main() {
    const { values, positionals } = parseArgs({
        options: {
            exe: { type: 'string' },
            codex: { type: 'string' },
            'require-batch': { type: 'boolean' },
            help: { type: 'boolean', short: 'h' }
        },
        allowPositionals: true
    });
    if (values.help) {
        console.log(usage);
        return;
    }
    assert.equal(process.platform, 'win32', 'This test runs on Windows');
    assert.ok(positionals.length <= 1 && !(values.exe && positionals.length), usage);
    const exe = path.resolve(values.exe ?? positionals[0] ?? path.join(__dirname, '..', 'bin', 'RCEasyControl.exe'));
    const codex = findCodex(values.codex);
    for (const file of [exe, codex]) {
        assert.ok(path.extname(file).toLowerCase() === '.exe' &&
            fs.statSync(file, { throwIfNoEntry: false })?.isFile(), `Expected a native executable: ${file}`);
    }
    await smokeTest(exe, codex, values['require-batch']);
}

main().catch(error => {
    console.error(error.message);
    process.exitCode = 1;
});
