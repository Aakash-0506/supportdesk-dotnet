const el = (id) => document.getElementById(id);
const loginForm = el('login-form');
const createForm = el('create-form');
const screenshotInput = el('ticket-evidence');
const editForm = el('edit-form');
const detailDialog = el('detail-dialog');
const state = { user: null, page: 1, lastPage: 1, detail: null, saving: false, dirty: false, reviewSuggestion: false };
const filters = { q: '', status: '', priority: '', queue: '', sort: 'Updated' };
let listRequest = 0;
let detailRequest = 0;
let listTimer;
let slaWarnings = [];
let liveConnection;
let liveRetry;
let sessionEnding = false;
const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });

function label(value) {
    return value === 'InProgress' ? 'In progress' : value;
}

function textElement(tag, value, className = '') {
    const node = document.createElement(tag);
    node.textContent = value;
    if (className) node.className = className;
    return node;
}

function badge(value) {
    return textElement('span', label(value), `pill ${value.toLowerCase()}`);
}

function message(id, value = '') {
    el(id).textContent = value;
    el(id).hidden = !value;
}

async function api(path, method = 'GET', body, formToken) {
    const headers = new Headers();
    const options = { method, cache: 'no-store', headers };
    if (formToken) headers.set('X-CSRF-Token', formToken);
    if (body instanceof FormData) {
        options.body = body;
    } else if (body !== undefined) {
        headers.set('Content-Type', 'application/json');
        options.body = JSON.stringify(body);
    }
    const response = await fetch(`/api${path}`, options);
    if (!response.ok) {
        if (response.status === 401 && (state.user || sessionEnding)) {
            endSession();
            // Navigation is in progress. Do not render an API failure on the outgoing page.
            return new Promise(() => {});
        }
        const problem = await response.json().catch(() => null);
        const validation = problem?.errors && Object.values(problem.errors).flat().join(' ');
        const title = response.status === 413 ? 'The upload is too large. Choose smaller screenshots.' : problem?.title;
        const error = new Error(validation || title || `Request failed (${response.status}).`);
        error.status = response.status;
        throw error;
    }
    return response.status === 204 ? null : response.json();
}

async function login(email, password) {
    message('login-message');
    const controls = el('login').querySelectorAll('button');
    controls.forEach(button => { button.disabled = true; });
    try {
        const session = await api('/session', 'POST', { email, password });
        loginForm.reset();
        await openWorkspace(session);
    } catch (error) {
        message('login-message', error.message);
    } finally {
        controls.forEach(button => { button.disabled = false; });
    }
}

async function openWorkspace(session) {
    const agents = session.role === 'Agent' ? await api('/tickets/agents') : [];
    state.user = session;
    el('account-name').textContent = session.name;
    el('account-role').textContent = session.role === 'Agent' ? 'Support agent' : session.role === 'Admin' ? 'Administrator' : 'Employee';
    el('avatar').textContent = session.name.trim().split(/\s+/).slice(0, 2).map(word => word[0]).join('').toUpperCase();
    el('page-heading').textContent = session.role === 'Agent' ? 'Support tickets' : 'My tickets';
    el('page-subtitle').textContent = session.role === 'Agent' ?
        'Triage, assign, and resolve IT requests.' : 'Submit and track your IT requests.';
    el('ticket-list-heading').textContent = session.role === 'Agent' ? 'Ticket queue' : 'Your requests';
    el('assignee').replaceChildren(new Option('Unassigned', ''),
        ...agents.map(agent => new Option(agent.name, agent.id)));
    el('login').hidden = true;
    el('workspace').hidden = false;
    el('dashboard').hidden = session.role === 'Admin';
    el('admin-view').hidden = session.role !== 'Admin';
    el('queue-filter-field').hidden = session.role !== 'Agent';
    el('queue-metrics').hidden = session.role !== 'Agent';
    if (session.role === 'Admin') {
        await loadAccounts();
        return;
    }
    await refreshList();
    startLiveUpdates();
}

async function refreshList() {
    if (!state.user) return;
    const request = ++listRequest;
    const params = new URLSearchParams({ page: state.page });
    for (const [key, value] of Object.entries(filters)) if (value) params.set(key, value);
    try {
        const [result, counts] = await Promise.all([api(`/tickets?${params}`), api('/tickets/counts')]);
        if (request !== listRequest) return;
        const lastPage = Math.max(1, Math.ceil(result.total / result.pageSize));
        state.lastPage = lastPage;
        if (state.page > lastPage) {
            state.page = lastPage;
            await refreshList();
            return;
        }
        for (const [key, value] of Object.entries(counts)) el(`count-${key}`).textContent = value;
        slaWarnings = [];
        const rows = result.items.map(renderRow);
        el('ticket-rows').replaceChildren(...rows);
        el('empty-state').hidden = rows.length > 0;
        el('result-count').textContent = `${result.total} ${result.total === 1 ? 'ticket' : 'tickets'}`;
        el('page-number').textContent = `Page ${result.page} of ${lastPage}`;
        el('prev-page').disabled = state.page <= 1;
        el('next-page').disabled = state.page >= lastPage;
        message('page-message');
    } catch (error) {
        if (request === listRequest) message('page-message', error.message);
    }
}

function scheduleListRefresh() {
    if (listTimer) return;
    listTimer = setTimeout(() => {
        listTimer = undefined;
        refreshList();
        if (el('queue-metrics').open) loadMetrics();
    }, 220);
}

function renderRow(ticket) {
    const row = document.createElement('tr');
    const first = document.createElement('td');
    const button = textElement('button', ticket.title, 'ticket-link');
    button.type = 'button';
    button.addEventListener('click', () => openTicket(ticket.id));
    first.append(button, textElement('span', `#${ticket.id} · ${ticket.category} · ${ticket.employee}`, 'row-meta'));
    row.append(first);
    const statusCell = row.insertCell();
    statusCell.append(badge(ticket.status));
    const warning = textElement('span', '', 'row-meta sla-warning');
    const entry = { node: warning, ticket };
    updateSlaWarning(entry);
    slaWarnings.push(entry);
    statusCell.append(warning);
    row.insertCell().append(badge(ticket.priority));
    row.insertCell().textContent = ticket.assignee || 'Unassigned';
    row.insertCell().textContent = dateFormat.format(new Date(ticket.updatedAt));
    return row;
}

async function openTicket(id) {
    const request = ++detailRequest;
    try {
        const ticket = await api(`/tickets/${id}`);
        if (request !== detailRequest) return;
        renderDetail(ticket);
        if (!detailDialog.open) detailDialog.showModal();
    } catch (error) {
        if (request !== detailRequest) return;
        message(detailDialog.open ? 'detail-message' : 'page-message', error.message);
    }
}

function renderDetail(ticket) {
    if (state.detail?.id !== ticket.id) {
        el('similar-tickets').open = false;
        el('similar-list').replaceChildren();
        message('similar-status');
        message('draft-status');
    }
    state.detail = ticket;
    state.dirty = false;
    state.reviewSuggestion = false;
    const isAgent = state.user.role === 'Agent';
    el('ticket-label').textContent = `Ticket #${ticket.id}`;
    el('detail-title').textContent = ticket.title;
    el('detail-meta').textContent = `${ticket.employee} · ${dateFormat.format(new Date(ticket.createdAt))} · ${ticket.assignee || 'Unassigned'}`;
    el('detail-description').textContent = ticket.description;
    const sla = ticket.sla;
    el('detail-sla').textContent = sla ? [
        sla.firstResponseAt ? `First reply ${dateFormat.format(new Date(sla.firstResponseAt))}` : `First reply due ${dateFormat.format(new Date(sla.responseDueAt))}`,
        sla.resolvedAt ? `Resolved ${dateFormat.format(new Date(sla.resolvedAt))}` : `Resolution due ${dateFormat.format(new Date(sla.resolutionDueAt))}`
    ].join(' · ') : '';
    renderEvidence(ticket);
    renderComments(ticket.comments ?? []);
    el('internal-note-field').hidden = !isAgent;
    el('draft-reply').hidden = !isAgent || !state.user.triageEnabled;
    el('similar-tickets').hidden = !isAgent;
    el('detail-badges').replaceChildren(badge(ticket.status), badge(ticket.priority), badge(ticket.category));
    el('activity-list').replaceChildren(...ticket.activity.map(entry => {
        const row = textElement('li', `${entry.actor} · ${entry.message}`);
        const time = textElement('time', dateFormat.format(new Date(entry.at)));
        time.dateTime = entry.at;
        row.append(time);
        return row;
    }));
    editForm.hidden = !isAgent;
    el('triage-panel').hidden = !isAgent;
    el('reload-detail').hidden = true;
    message('detail-message');
    if (isAgent) {
        editForm.elements.status.value = ticket.status;
        editForm.elements.priority.value = ticket.priority;
        editForm.elements.category.value = ticket.category;
        editForm.elements.assigneeId.value = ticket.assigneeId ?? '';
        renderTriage(ticket);
    }
}

function slaWarning(ticket) {
    if (!ticket.sla || ticket.status === 'Resolved') return '';
    const { firstResponseAt, responseDueAt, resolutionDueAt } = ticket.sla;
    const now = Date.now();
    const responseLeft = firstResponseAt ? Infinity : new Date(responseDueAt).getTime() - now;
    const resolutionLeft = new Date(resolutionDueAt).getTime() - now;
    if (resolutionLeft < 0) return 'Resolution overdue';
    if (responseLeft < 0) return 'First reply overdue';
    if (responseLeft < 30 * 60 * 1000) return 'First reply due soon';
    if (resolutionLeft < 30 * 60 * 1000) return 'Resolution due soon';
    return '';
}

function updateSlaWarning({ node, ticket }) {
    node.textContent = slaWarning(ticket);
    node.hidden = !node.textContent;
}

setInterval(() => { if (!document.hidden) slaWarnings.forEach(updateSlaWarning); }, 30000);

function renderComments(comments) {
    el('comment-list').replaceChildren(...comments.map(comment => {
        const item = document.createElement('li');
        if (comment.isInternalNote) item.classList.add('internal-note');
        const kind = comment.isInternalNote ? ' · Agent-only note' : '';
        item.append(textElement('strong', `${comment.author}${kind}`),
            textElement('time', dateFormat.format(new Date(comment.at))), textElement('p', comment.body));
        return item;
    }));
}

function renderEvidence(ticket) {
    const evidence = ticket.evidence ?? [];
    el('ticket-evidence-section').hidden = evidence.length === 0;
    el('ticket-evidence-list').replaceChildren(...evidence.map(file => {
        const item = document.createElement('li');
        const link = textElement('a', file.fileName);
        link.href = `/api/tickets/${ticket.id}/evidence/${file.id}`;
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        link.setAttribute('aria-label', `View ${file.fileName} in a new tab`);
        item.append(link, textElement('small', `${Math.max(1, Math.ceil(file.sizeBytes / 1024))} KB`));
        return item;
    }));
}

function renderTriage(ticket) {
    const suggestion = ticket.suggestion;
    message('log-finding', suggestion?.logFinding ? `Log finding: ${suggestion.logFinding}` : '');
    el('use-suggestion').hidden = !suggestion;
    el('retry-triage').hidden = ticket.triageStatus !== 'ManualReview' || !state.user.triageEnabled;
    el('triage-badges').replaceChildren();
    if (suggestion) {
        el('triage-title').textContent = suggestion.source === 'Ai' ? 'AI suggestion' : 'Demo suggestion';
        el('triage-description').textContent = suggestion.summary;
        el('triage-badges').append(badge(suggestion.category), badge(suggestion.priority));
        return;
    }
    const pending = ticket.triageStatus === 'Pending';
    el('triage-title').textContent = pending ? 'Triage pending' : 'Manual review';
    el('triage-description').textContent = pending ? 'Waiting for a triage suggestion.' :
        'Set the category and priority below.';
}

function setLive(value, connected = false) {
    el('live-status').textContent = value;
    el('live-status').classList.toggle('is-live', connected);
}

async function endSession() {
    if (sessionEnding) return;
    sessionEnding = true;
    state.user = null;
    await Promise.race([stopLiveUpdates(), new Promise(resolve => setTimeout(resolve, 350))]);
    location.replace('/?session=expired');
}

async function stopLiveUpdates() {
    clearTimeout(liveRetry);
    liveRetry = undefined;
    const connection = liveConnection;
    liveConnection = undefined;
    await connection?.stop().catch(() => {});
}

async function startLiveUpdates() {
    if (liveConnection || !state.user) return;
    if (typeof signalR === 'undefined') {
        setLive('Live updates unavailable');
        return;
    }
    const connection = new signalR.HubConnectionBuilder().withUrl('/hubs/tickets')
        .withAutomaticReconnect([0, 2000, 5000, 10000]).build();
    liveConnection = connection;
    connection.on('SessionEnded', endSession);
    let refreshTimer;
    let changedDetailId;
    connection.on('TicketChanged', (id) => {
        scheduleListRefresh();
        if (state.detail?.id === id && !state.saving) changedDetailId = id;
        if (refreshTimer) return;
        refreshTimer = setTimeout(() => {
            refreshTimer = undefined;
            const detailId = changedDetailId;
            changedDetailId = undefined;
            if (!detailId || state.detail?.id !== detailId || !detailDialog.open || state.saving) return;
            if (state.dirty) {
                message('detail-message', 'This ticket has a new update. Reload it before saving your changes.');
                el('reload-detail').hidden = false;
                return;
            }
            openTicket(detailId);
        }, 200);
    });
    connection.onreconnecting(() => {
        setLive('Reconnecting');
        verifySession();
    });
    connection.onreconnected(() => {
        setLive('Live updates', true);
        refreshList();
        if (detailDialog.open && !state.dirty && !state.saving && state.detail) openTicket(state.detail.id);
    });
    connection.onclose(async () => {
        if (!state.user || liveConnection !== connection) return;
        await verifySession();
        retry();
    });

    async function verifySession() {
        if (state.user) await api('/session').catch(() => {});
    }

    function retry() {
        if (!state.user || liveConnection !== connection || liveRetry) return;
        liveRetry = setTimeout(() => {
            liveRetry = undefined;
            connect(true);
        }, 5000);
    }

    async function connect(reconnecting = false) {
        if (!state.user || liveConnection !== connection) return;
        try {
            await connection.start();
            setLive('Live updates', true);
            if (reconnecting) refreshList();
        } catch {
            setLive('Reconnecting');
            await verifySession();
            retry();
        }
    }
    await connect();
}

async function editTicket(path, method, payload) {
    if (state.saving) return;
    state.saving = true;
    const id = state.detail.id;
    editForm.querySelector('button[type="submit"]').disabled = true;
    el('retry-triage').disabled = true;
    try {
        const result = await api(path, method, payload);
        if (detailDialog.open && state.detail?.id === id) {
            renderDetail(result);
        }
        scheduleListRefresh();
    } catch (error) {
        if (detailDialog.open && state.detail?.id === id) {
            message('detail-message', error.message);
            el('reload-detail').hidden = error.status !== 409;
        }
    } finally {
        state.saving = false;
        editForm.querySelector('button[type="submit"]').disabled = false;
        el('retry-triage').disabled = false;
    }
}

function applyFilters() {
    filters.q = el('search').value.trim();
    filters.status = el('status-filter').value;
    filters.priority = el('priority-filter').value;
    filters.queue = el('queue-filter').value;
    filters.sort = el('sort-filter').value;
    state.page = 1;
    document.querySelectorAll('.stat').forEach(button => {
        button.setAttribute('aria-pressed', String(button.dataset.status === filters.status));
    });
    refreshList();
}

loginForm.addEventListener('submit', event => {
    event.preventDefault();
    login(loginForm.elements.email.value, loginForm.elements.password.value);
});
document.querySelectorAll('[data-demo]').forEach(button => button.addEventListener('click', () =>
    login(`${button.dataset.demo}@supportdesk.local`, 'SupportDesk!123')));
document.querySelectorAll('[data-close]').forEach(button => button.addEventListener('click', () =>
    el(button.dataset.close).close()));
el('sign-out').addEventListener('click', async () => {
    try { await api('/session', 'DELETE'); }
    catch (error) { if (error.status !== 401) { message('page-message', error.message); return; } }
    state.user = null;
    await stopLiveUpdates();
    location.reload();
});
el('filters').addEventListener('submit', event => { event.preventDefault(); applyFilters(); });
el('prev-page').addEventListener('click', () => { state.page = Math.max(1, state.page - 1); refreshList(); });
el('next-page').addEventListener('click', () => { state.page = Math.min(state.lastPage, state.page + 1); refreshList(); });
document.querySelectorAll('.stat').forEach(button => button.addEventListener('click', () => {
    el('status-filter').value = button.dataset.status;
    applyFilters();
}));
el('create-open').addEventListener('click', () => {
    createForm.reset();
    updateScreenshotSelection();
    message('create-message');
    el('create-dialog').showModal();
});

function updateScreenshotSelection() {
    const files = [...screenshotInput.files];
    el('selected-evidence').replaceChildren(...files.map(file => textElement('li', file.name)));
    el('selected-evidence').hidden = files.length === 0;
    el('clear-evidence').hidden = files.length === 0;
}

screenshotInput.addEventListener('change', () => {
    updateScreenshotSelection();
    message('create-message');
});
el('clear-evidence').addEventListener('click', () => {
    screenshotInput.value = '';
    updateScreenshotSelection();
    message('create-message');
});

createForm.addEventListener('submit', async event => {
    event.preventDefault();
    const submit = createForm.querySelector('button[type="submit"]');
    submit.disabled = true;
    message('create-message');
    try {
        const files = [...screenshotInput.files];
        if (files.length > 3) throw new Error('Attach at most three files.');
        if (files.some(file => file.size === 0 || file.size > 2 * 1024 * 1024)) {
            throw new Error('Each attachment must be non-empty and no larger than 2 MB.');
        }
        if (files.some(file => /\.(txt|log)$/i.test(file.name) && file.size > 256 * 1024))
            throw new Error('Text logs must be 256 KB or smaller.');
        const form = new FormData(createForm);
        let ticket;
        if (files.length) {
            const { token } = await api('/session/antiforgery');
            ticket = await api('/tickets', 'POST', form, token);
        } else {
            ticket = await api('/tickets', 'POST', { title: form.get('title'), description: form.get('description') });
        }
        el('create-dialog').close();
        await openTicket(ticket.id);
        scheduleListRefresh();
    } catch (error) {
        message('create-message', error.message);
    } finally {
        submit.disabled = false;
    }
});
editForm.addEventListener('change', () => { state.dirty = true; });
editForm.addEventListener('submit', event => {
    event.preventDefault();
    const input = Object.fromEntries(new FormData(editForm));
    input.revision = state.detail.revision;
    input.reviewSuggestion = state.reviewSuggestion;
    input.assigneeId = input.assigneeId ? Number(input.assigneeId) : null;
    editTicket(`/tickets/${state.detail.id}`, 'PUT', input);
});
el('use-suggestion').addEventListener('click', () => {
    editForm.elements.category.value = state.detail.suggestion.category;
    editForm.elements.priority.value = state.detail.suggestion.priority;
    state.dirty = true;
    state.reviewSuggestion = true;
});
el('retry-triage').addEventListener('click', () =>
    editTicket(`/tickets/${state.detail.id}/triage/retry`, 'POST', { revision: state.detail.revision }));
el('reload-detail').addEventListener('click', () => openTicket(state.detail.id));
detailDialog.addEventListener('close', () => { detailRequest++; state.detail = null; el('comment-form').reset(); });

el('draft-reply').addEventListener('click', async event => {
    if (!state.detail) return;
    const id = state.detail.id;
    const form = el('comment-form');
    const body = form.elements.body;
    if (body.value.trim()) {
        message('draft-status', 'Post or clear your current reply first.');
        return;
    }
    const button = event.currentTarget;
    button.disabled = true;
    message('draft-status', 'Preparing a draft…');
    try {
        const { token } = await api('/session/antiforgery');
        const draft = await api(`/tickets/${id}/ai-draft`, 'POST', undefined, token);
        if (!detailDialog.open || state.detail?.id !== id) return;
        if (body.value.trim()) {
            message('draft-status', 'Your reply was kept. Clear it before drafting again.');
            return;
        }
        body.value = draft.reply;
        form.elements.isInternalNote.checked = false;
        message('draft-status', draft.source === 'Ai' ? 'AI draft. Review and edit before posting.' :
            'Demo draft. Review and edit before posting.');
        body.focus();
    } catch (error) {
        if (state.detail?.id === id) message('draft-status', error.message);
    } finally {
        button.disabled = false;
    }
});

el('similar-tickets').addEventListener('toggle', async event => {
    if (!event.currentTarget.open || !state.detail) return;
    const id = state.detail.id;
    message('similar-status', 'Finding similar resolved tickets…');
    try {
        const matches = await api(`/tickets/${id}/similar`);
        if (!detailDialog.open || state.detail?.id !== id) return;
        el('similar-list').replaceChildren(...matches.map(ticket => {
            const item = document.createElement('li');
            const open = textElement('button', `#${ticket.id} ${ticket.title}`, 'ticket-link');
            open.type = 'button';
            open.addEventListener('click', () => {
                if (el('comment-form').elements.body.value.trim()) {
                    message('similar-status', 'Post or clear your unsent reply before opening another ticket.');
                    return;
                }
                el('comment-form').reset();
                openTicket(ticket.id);
            });
            item.append(open);
            if (ticket.closingReply) item.append(textElement('p', ticket.closingReply));
            return item;
        }));
        message('similar-status', matches.length ? '' : 'No similar resolved tickets found.');
    } catch (error) {
        if (state.detail?.id === id) message('similar-status', error.message);
    }
});

el('comment-form').addEventListener('submit', async event => {
    event.preventDefault();
    if (!state.detail || state.saving) return;
    if (state.dirty) {
        message('detail-message', 'Save or reload the ticket changes before posting a message.');
        return;
    }
    const form = event.currentTarget;
    const id = state.detail.id;
    const button = form.querySelector('button[type="submit"]');
    state.saving = true;
    button.disabled = true;
    try {
        await api(`/tickets/${id}/comments`, 'POST', { body: form.elements.body.value,
            isInternalNote: state.user.role === 'Agent' && form.elements.isInternalNote.checked });
        form.reset();
        message('draft-status');
        if (detailDialog.open && state.detail?.id === id) await openTicket(id);
        scheduleListRefresh();
    } catch (error) {
        message('detail-message', error.message);
    } finally {
        state.saving = false;
        button.disabled = false;
    }
});

async function loadMetrics() {
    try {
        const result = await api('/tickets/metrics');
        const average = result.averageResolutionMinutes == null ? 'No recorded resolutions' : `${Math.round(result.averageResolutionMinutes)} minutes`;
        const acceptance = result.reviewed ? `${Math.round(100 * result.accepted / result.reviewed)}% (${result.accepted} of ${result.reviewed})` : 'No reviewed suggestions';
        const categories = result.categories.map(item => `${item.category} ${item.count}`).join(' · ');
        el('metrics-results').replaceChildren(textElement('dt', 'Average resolution time'), textElement('dd', average),
            textElement('dt', 'Suggestion acceptance'), textElement('dd', acceptance),
            textElement('dt', 'Tickets by category'), textElement('dd', categories || 'No tickets'));
    } catch (error) {
        message('page-message', error.message);
    }
}

el('queue-metrics').addEventListener('toggle', () => { if (el('queue-metrics').open) loadMetrics(); });

async function loadAccounts() {
    try {
        const accounts = await api('/accounts');
        el('account-list').replaceChildren(...accounts.map(account => {
            const row = document.createElement('li');
            const status = account.isActive ? 'Active' : 'Inactive';
            row.append(textElement('span', `${account.name} · ${account.email} · ${account.role} · ${status}`));
            if (account.isActive) row.append(accountButton('Issue reset code', async () => {
                const { token } = await api('/session/antiforgery');
                const reset = await api(`/accounts/${account.id}/reset-token`, 'POST', undefined, token);
                message('admin-message', `Reset code for ${account.email}: ${reset.token} · Expires ${dateFormat.format(new Date(reset.expiresAt))}`);
            }));
            if (account.role !== 'Admin') {
                const role = document.createElement('select');
                role.setAttribute('aria-label', `Role for ${account.email}`);
                role.replaceChildren(new Option('Employee'), new Option('Agent'));
                role.value = account.role;
                row.append(role, accountButton('Save role', () => changeAccount(account.id, { role: role.value }, 'Role saved.')),
                    accountButton(account.isActive ? 'Deactivate' : 'Reactivate', () =>
                        changeAccount(account.id, { isActive: !account.isActive }, account.isActive ? 'Account deactivated.' : 'Account reactivated.')));
                if (account.isActive) row.append(accountButton('Revoke sessions', () =>
                    changeAccount(account.id, { revokeSessions: true }, 'Sessions revoked.')));
            }
            return row;
        }));
    } catch (error) {
        message('admin-message', error.message);
    }
}

function accountButton(labelText, action) {
    const button = textElement('button', labelText, 'secondary');
    button.type = 'button';
    button.addEventListener('click', async () => {
        button.disabled = true;
        try { await action(); }
        catch (error) { message('admin-message', error.message); }
        finally { button.disabled = false; }
    });
    return button;
}

async function changeAccount(id, change, confirmation) {
    const { token } = await api('/session/antiforgery');
    await api(`/accounts/${id}`, 'PATCH', change, token);
    message('admin-message', confirmation);
    await loadAccounts();
}

el('admin-form').addEventListener('submit', async event => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    button.disabled = true;
    try {
        const { token } = await api('/session/antiforgery');
        await api('/accounts', 'POST', Object.fromEntries(new FormData(form)), token);
        form.reset();
        message('admin-message', 'Account created.');
        await loadAccounts();
    } catch (error) {
        message('admin-message', error.message);
    } finally {
        button.disabled = false;
    }
});

let accountMode = 'register';
function openAccountForm(mode) {
    accountMode = mode;
    const form = el('account-form');
    const resetting = mode === 'reset';
    form.reset();
    el('register-name').hidden = resetting;
    el('reset-code').hidden = !resetting;
    form.elements.name.required = !resetting;
    form.elements.token.required = resetting;
    const labelText = resetting ? 'Reset password' : 'Create account';
    el('account-dialog-title').textContent = labelText;
    el('account-submit').textContent = labelText;
    message('account-message');
    el('account-dialog').showModal();
}

el('register-open').addEventListener('click', () => openAccountForm('register'));
el('reset-open').addEventListener('click', () => openAccountForm('reset'));
el('account-form').addEventListener('submit', async event => {
    event.preventDefault();
    const form = event.currentTarget;
    const data = Object.fromEntries(new FormData(form));
    const submit = el('account-submit');
    submit.disabled = true;
    try {
        if (accountMode === 'reset') {
            await api('/accounts/reset-password', 'POST', { email: data.email, token: data.token, newPassword: data.password });
            el('account-dialog').close();
            message('login-message', 'Password updated. Sign in with your new password.');
        } else {
            await api('/accounts/register', 'POST', { name: data.name, email: data.email, password: data.password });
            el('account-dialog').close();
            await login(data.email, data.password);
        }
        form.reset();
    } catch (error) {
        message('account-message', error.message);
    } finally {
        submit.disabled = false;
    }
});

if (new URLSearchParams(location.search).get('session') === 'expired')
    message('login-message', 'Your session ended. Sign in again to continue.');
api('/session/options').then(options => {
    el('demo-accounts').hidden = !options.demoEnabled;
    el('register-open').hidden = !options.registrationEnabled;
}).catch(error => {
    if (error.status === 404) el('demo-accounts').hidden = false;
    else message('login-message', error.message);
});
api('/session').then(openWorkspace).catch(error => {
    if (error.status !== 401) message('login-message', error.message);
});
