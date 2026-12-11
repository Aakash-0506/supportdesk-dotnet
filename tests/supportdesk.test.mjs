import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';
import { test } from 'node:test';
import { crc32, deflateSync } from 'node:zlib';

const base = new URL(process.env.SUPPORTDESK_TEST_URL || 'http://127.0.0.1:5134');
if (base.protocol !== 'http:' || base.hostname !== '127.0.0.1' || base.port === '5129') {
    throw new Error('Run this write-and-load suite against a separate loopback test instance and database.');
}

const password = 'SupportDesk!123';
const description = 'The VPN disconnects during calls and everyone is blocked company-wide.';
const marker = `Verification ${Date.now()}`;
const metadataMarker = 'private-test-image-metadata';

function pngChunk(type, content) {
    const bytes = Buffer.concat([Buffer.from(type), content]);
    const length = Buffer.alloc(4);
    length.writeUInt32BE(content.length);
    const checksum = Buffer.alloc(4);
    checksum.writeUInt32BE(crc32(bytes));
    return Buffer.concat([length, bytes, checksum]);
}

function samplePng() {
    const header = Buffer.alloc(13);
    header.writeUInt32BE(2, 0);
    header.writeUInt32BE(2, 4);
    header[8] = 8;
    header[9] = 2;
    const pixels = Buffer.from([0, 255, 0, 0, 0, 255, 0, 0, 0, 0, 255, 255, 255, 255]);
    return Buffer.concat([
        Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]),
        pngChunk('IHDR', header),
        pngChunk('tEXt', Buffer.from(`Comment\0${metadataMarker}`)),
        pngChunk('IDAT', deflateSync(pixels)),
        pngChunk('IEND', Buffer.alloc(0))
    ]);
}

const screenshot = samplePng();
const imageFile = { name: 'vpn-error.png', content: screenshot };

class Client {
    #cookies = new Map();

    async request(path, { method = 'GET', json, form, csrf } = {}) {
        const headers = new Headers();
        if (this.#cookies.size) headers.set('Cookie', [...this.#cookies.values()].join('; '));
        if (json !== undefined) headers.set('Content-Type', 'application/json');
        if (csrf) headers.set('X-CSRF-Token', csrf);
        const response = await fetch(new URL(`/api${path}`, base), {
            method, headers, body: form ?? JSON.stringify(json), redirect: 'manual', signal: AbortSignal.timeout(15000)
        });
        for (const cookie of response.headers.getSetCookie()) {
            const pair = cookie.split(';', 1)[0];
            this.#cookies.set(pair.slice(0, pair.indexOf('=')), pair);
        }
        return response;
    }

    async login(role) {
        return readJson(await this.request('/session', {
            method: 'POST', json: { email: `${role}@supportdesk.local`, password }
        }), 200);
    }

    async formToken() {
        const { token } = await readJson(await this.request('/session/antiforgery'), 200);
        assert.ok(token);
        return token;
    }

    upload(title, files, csrf) {
        const form = new FormData();
        form.set('title', title);
        form.set('description', description);
        for (const file of files) form.append('evidence', new Blob([file.content], { type: 'image/png' }), file.name);
        return this.request('/tickets', { method: 'POST', form, csrf });
    }
}

async function readJson(response, status) {
    const body = await response.text();
    assert.equal(response.status, status, body.slice(0, 400));
    return JSON.parse(body);
}

async function expectStatus(response, status) {
    const body = await response.text();
    assert.equal(response.status, status, body.slice(0, 400));
}

async function waitForSuggestion(agent, id) {
    for (let attempt = 0; attempt < 30; attempt++) {
        const ticket = await readJson(await agent.request(`/tickets/${id}`), 200);
        if (ticket.triageStatus === 'Suggested') return ticket;
        await delay(250);
    }
    throw new Error(`No triage suggestion for ticket ${id}. Run the test instance in Demo mode.`);
}

async function runLoad(total, concurrencyCount, operation) {
    let next = 0;
    const durations = [];
    const started = performance.now();
    await Promise.all(Array.from({ length: concurrencyCount }, async () => {
        while (next < total) {
            const index = next++;
            const began = performance.now();
            await operation(index);
            durations.push(performance.now() - began);
        }
    }));
    durations.sort((a, b) => a - b);
    return { p95Ms: Math.round(durations[Math.ceil(total * .95) - 1]),
        requestsPerSecond: Math.round(total * 1000 / (performance.now() - started)) };
}

test('SupportDesk ticket evidence, authorisation, triage, and local load', async suite => {
    const anonymous = new Client();
    const employee = new Client();
    const other = new Client();
    const agent = new Client();
    await Promise.all([employee.login('employee'), other.login('employee2'), agent.login('agent')]);
    const csrf = await employee.formToken();
    let ticket;
    let evidenceRoute;

    await suite.test('ticket creation accepts text only and persists screenshots with the ticket', async () => {
        const ordinary = await readJson(await employee.request('/tickets', {
            method: 'POST', json: { title: `${marker} text-only`, description }
        }), 201);
        assert.deepEqual(ordinary.evidence, []);
        const files = [imageFile, { ...imageFile, name: 'vpn-settings.png' },
            { name: 'vpn-status.log', content: Buffer.from('VPN connection lost\n') }];
        ticket = await readJson(await employee.upload(`${marker} screenshot`, files, csrf), 201);
        assert.equal(ticket.evidence.length, 3);
        assert.equal(ticket.evidence[0].fileName, 'vpn-error.png');
        assert.equal(ticket.evidence[0].contentType, 'image/png');
        assert.ok(ticket.evidence[0].sizeBytes > 0);
        assert.deepEqual(Object.keys(ticket.evidence[0]).sort(), ['contentType', 'fileName', 'id', 'sizeBytes']);
        evidenceRoute = `/tickets/${ticket.id}/evidence/${ticket.evidence[0].id}`;
        const saved = await readJson(await employee.request(`/tickets/${ticket.id}`), 200);
        assert.deepEqual(saved.evidence, ticket.evidence);
        const log = saved.evidence.find(file => file.fileName === 'vpn-status.log');
        assert.equal(log?.contentType, 'text/plain; charset=utf-8');
        const logResponse = await employee.request(`/tickets/${ticket.id}/evidence/${log.id}`);
        assert.equal(logResponse.status, 200);
        assert.equal(await logResponse.text(), 'VPN connection lost\n');
    });
    if (!ticket || !evidenceRoute) return;

    await suite.test('only the owner or an agent can see evidence and embedded metadata is discarded', async () => {
        await expectStatus(await anonymous.request(evidenceRoute), 401);
        await expectStatus(await other.request(`/tickets/${ticket.id}`), 404);
        await expectStatus(await other.request(evidenceRoute), 404);
        const visibleToOther = await readJson(await other.request(`/tickets?q=${encodeURIComponent(marker)}`), 200);
        assert.equal(visibleToOther.total, 0);
        const ownedByOther = await readJson(await other.request('/tickets', {
            method: 'POST', json: { title: `${marker} other account`, description }
        }), 201);
        await expectStatus(await other.request(`/tickets/${ownedByOther.id}/evidence/${ticket.evidence[0].id}`), 404);

        const view = await agent.request(evidenceRoute);
        assert.equal(view.status, 200);
        assert.equal(view.headers.get('content-type'), 'image/png');
        assert.match(view.headers.get('content-disposition'), /inline;.*vpn-error\.png/);
        assert.match(view.headers.get('cache-control'), /no-store/);
        assert.equal(view.headers.get('x-content-type-options'), 'nosniff');
        const image = Buffer.from(await view.arrayBuffer());
        assert.equal(image.length, ticket.evidence[0].sizeBytes);
        assert.deepEqual(image.subarray(0, 8), screenshot.subarray(0, 8));
        assert.equal(image.includes(metadataMarker), false);
        const ownerDownload = await employee.request(`${evidenceRoute}?download=true`);
        assert.equal(ownerDownload.status, 200);
        assert.match(ownerDownload.headers.get('content-disposition'), /attachment;.*vpn-error\.png/);
        assert.deepEqual(Buffer.from(await ownerDownload.arrayBuffer()), image);
    });

    await suite.test('missing form tokens and invalid files are rejected without saving partial tickets', async () => {
        const prefix = `${marker} rejected`;
        await expectStatus(await employee.upload(`${prefix} token`, [imageFile]), 400);
        await expectStatus(await employee.upload(`${prefix} disguise`, [imageFile, {
            name: 'not-an-image.png', content: Buffer.from('This is a text file.')
        }], csrf), 400);
        await expectStatus(await employee.upload(`${prefix} incomplete`, [{
            name: 'incomplete.png', content: screenshot.subarray(0, 12)
        }], csrf), 400);
        await expectStatus(await employee.upload(`${prefix} count`, Array(4).fill(imageFile), csrf), 400);
        await expectStatus(await employee.upload(`${prefix} binary log`, [{
            name: 'binary.log', content: Buffer.from([0, 1, 255])
        }], csrf), 400);
        await expectStatus(await employee.upload(`${prefix} size`, [{
            name: 'oversized.png', content: Buffer.alloc(2 * 1024 * 1024 + 1)
        }], csrf), 400);
        const result = await readJson(await employee.request(`/tickets?q=${encodeURIComponent(prefix)}`), 200);
        assert.equal(result.total, 0);
    });

    await suite.test('triage suggests fields, an agent overrides them, and stale changes are rejected', async () => {
        const suggestion = await waitForSuggestion(agent, ticket.id);
        assert.equal(suggestion.suggestion.source, 'Demo');
        assert.equal(suggestion.suggestion.category, 'Network');
        assert.equal(suggestion.suggestion.priority, 'Urgent');
        assert.equal(suggestion.priority, 'Normal');
        const agents = await readJson(await agent.request('/tickets/agents'), 200);
        const update = { revision: suggestion.revision, status: 'InProgress', category: 'Network',
            priority: 'High', assigneeId: agents[0].id };
        await expectStatus(await employee.request(`/tickets/${ticket.id}`, { method: 'PUT', json: update }), 403);
        const changed = await readJson(await agent.request(`/tickets/${ticket.id}`, { method: 'PUT', json: update }), 200);
        assert.equal(changed.priority, 'High');
        assert.equal(changed.status, 'InProgress');
        await expectStatus(await agent.request(`/tickets/${ticket.id}`, { method: 'PUT', json: update }), 409);
    });

    await suite.test('240 mixed requests at 20-way concurrency', async context => {
        const prefix = `${marker} load`;
        await readJson(await agent.request('/tickets/counts'), 200);
        const metrics = await runLoad(240, 20, async number => {
            switch (number % 5) {
                case 0:
                    await readJson(await employee.request('/tickets', {
                        method: 'POST', json: { title: `${prefix} ${number}`, description }
                    }), 201);
                    break;
                case 1: {
                    const response = await agent.request(evidenceRoute);
                    assert.equal(response.status, 200);
                    await response.arrayBuffer();
                    break;
                }
                case 2: await readJson(await agent.request('/tickets?pageSize=10'), 200); break;
                case 3: await readJson(await employee.request(`/tickets/${ticket.id}`), 200); break;
                case 4: await readJson(await agent.request('/tickets/counts'), 200); break;
            }
        });
        context.diagnostic(JSON.stringify(metrics));
        assert.ok(metrics.p95Ms <= 2000, `p95 ${metrics.p95Ms} ms exceeded the 2 s local test target`);
        const result = await readJson(await employee.request(`/tickets?q=${encodeURIComponent(prefix)}`), 200);
        assert.equal(result.total, 48);
    });

    await suite.test('upload burst accepts screenshots or returns a controlled 429', async context => {
        const prefix = `${marker} burst`;
        let accepted = 0;
        let throttled = 0;
        const metrics = await runLoad(24, 24, async number => {
            const response = await employee.upload(`${prefix} ${number}`, [imageFile], csrf);
            if (response.status === 429) {
                await response.text();
                throttled++;
            } else {
                await readJson(response, 201);
                accepted++;
            }
        });
        context.diagnostic(JSON.stringify({ accepted, throttled, ...metrics }));
        assert.ok(accepted > 0);
        assert.equal(accepted + throttled, 24);
        const result = await readJson(await employee.request(`/tickets?q=${encodeURIComponent(prefix)}`), 200);
        assert.equal(result.total, accepted);
    });
});
