(function () {
    'use strict';

    if (window.__jfSingleShareClientLoaded) {
        return;
    }
    window.__jfSingleShareClientLoaded = true;

    const SHAREABLE_TYPES = new Set(['movie', 'series', 'season', 'episode', 'video']);
    const STYLE_ID = 'jf-singleshare-styles';
    const MODAL_ID = 'jf-singleshare-modal';

    let currentAuthKey = null;
    let permissions = null;
    let permissionsFetchInFlight = false;
    let lastPermissionsCheckMs = 0;
    let lastMenuContext = null;
    let scanScheduled = false;
    const itemMetadataCache = new Map();

    function getApiClient() {
        return window.ApiClient || null;
    }

    function getAuthKey() {
        const client = getApiClient();
        if (!client || typeof client.accessToken !== 'function' || typeof client.getCurrentUserId !== 'function') {
            return null;
        }
        const token = client.accessToken();
        const userId = client.getCurrentUserId();
        if (!token || !userId) {
            return null;
        }
        return userId + ':' + token;
    }

    function apiFetch(path, options) {
        const client = getApiClient();
        if (!client) {
            return Promise.reject(new Error('Jellyfin ApiClient is not available.'));
        }
        const url = client.getUrl(path);
        const headers = Object.assign({
            'Authorization': 'MediaBrowser Token="' + client.accessToken() + '"',
            'Content-Type': 'application/json'
        }, (options && options.headers) || {});

        return fetch(url, Object.assign({}, options, { headers: headers })).then(async function (res) {
            if (res.status === 204) {
                return null;
            }
            const text = await res.text();
            let data = null;
            try {
                data = text ? JSON.parse(text) : null;
            } catch (_) {
                data = null;
            }
            if (!res.ok) {
                throw new Error((data && data.error) || ('Request failed (' + res.status + ')'));
            }
            return data;
        });
    }

    function isShareableType(type) {
        return typeof type === 'string' && SHAREABLE_TYPES.has(type.trim().toLowerCase());
    }

    function escapeHtml(str) {
        const div = document.createElement('div');
        div.textContent = str == null ? '' : String(str);
        return div.innerHTML;
    }

    function copyTextToClipboard(text) {
        if (navigator.clipboard && navigator.clipboard.writeText) {
            return navigator.clipboard.writeText(text).then(function () { return true; }).catch(function () {
                return fallbackCopy(text);
            });
        }
        return Promise.resolve(fallbackCopy(text));
    }

    function fallbackCopy(text) {
        try {
            const ta = document.createElement('textarea');
            ta.value = text;
            ta.style.position = 'fixed';
            ta.style.opacity = '0';
            (document.fullscreenElement || document.body).appendChild(ta);
            ta.focus();
            ta.select();
            const ok = document.execCommand('copy');
            ta.remove();
            return ok;
        } catch (_) {
            return false;
        }
    }

    function ensureStyles() {
        if (document.getElementById(STYLE_ID)) {
            return;
        }
        const style = document.createElement('style');
        style.id = STYLE_ID;
        style.textContent = [
            '.ss-modal-backdrop {',
            '  position: fixed; inset: 0; z-index: 999999;',
            '  background: rgba(0, 0, 0, 0.72); backdrop-filter: blur(4px);',
            '  display: flex; align-items: center; justify-content: center; padding: 16px;',
            '  font-family: inherit; color: #f3f4f6;',
            '}',
            '.ss-modal {',
            '  width: 100%; max-width: 520px; max-height: 90vh; overflow-y: auto;',
            '  background: #181a20; border: 1px solid rgba(255,255,255,0.14);',
            '  border-radius: 12px; box-shadow: 0 24px 64px rgba(0,0,0,0.65);',
            '  padding: 20px 22px; box-sizing: border-box;',
            '}',
            '.ss-modal * { box-sizing: border-box; }',
            '.ss-modal-header { display: flex; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 14px; }',
            '.ss-modal-title { margin: 0; font-size: 1.15rem; font-weight: 700; display: flex; align-items: center; gap: 8px; }',
            '.ss-modal-close { background: transparent; border: none; color: #9ca3af; cursor: pointer; padding: 4px; border-radius: 6px; display: inline-flex; }',
            '.ss-modal-close:hover { color: #fff; background: rgba(255,255,255,0.08); }',
            '.ss-tabs { display: flex; gap: 8px; border-bottom: 1px solid rgba(255,255,255,0.1); margin-bottom: 14px; padding-bottom: 8px; }',
            '.ss-tab { background: transparent; border: 1px solid transparent; color: #9ca3af; padding: 6px 12px; border-radius: 6px; cursor: pointer; font-weight: 600; font-size: 0.88rem; }',
            '.ss-tab.active { background: rgba(0,164,220,0.16); border-color: rgba(0,164,220,0.45); color: #fff; }',
            '.ss-item-box { background: rgba(255,255,255,0.04); border: 1px solid rgba(255,255,255,0.09); border-radius: 8px; padding: 12px; margin-bottom: 14px; }',
            '.ss-item-name { font-weight: 700; font-size: 1rem; margin-bottom: 2px; }',
            '.ss-item-meta { color: #9ca3af; font-size: 0.84rem; }',
            '.ss-switcher { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 10px; }',
            '.ss-pill-btn { background: rgba(255,255,255,0.06); border: 1px solid rgba(255,255,255,0.14); color: #e5e7eb; padding: 5px 10px; border-radius: 999px; font-size: 0.8rem; cursor: pointer; font-weight: 600; }',
            '.ss-pill-btn.active { background: #00a4dc; border-color: #00a4dc; color: #fff; }',
            '.ss-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 10px; margin-bottom: 12px; }',
            '@media (max-width: 480px) { .ss-grid { grid-template-columns: 1fr; } }',
            '.ss-field { display: flex; flex-direction: column; gap: 4px; margin-bottom: 10px; }',
            '.ss-field label { font-size: 0.82rem; color: #cbd5e1; font-weight: 600; }',
            '.ss-field input[type="number"], .ss-field input[type="text"] {',
            '  width: 100%; padding: 8px 10px; border-radius: 6px;',
            '  border: 1px solid rgba(255,255,255,0.16); background: #101218; color: #fff; font-size: 0.92rem;',
            '}',
            '.ss-check { display: flex; align-items: center; gap: 8px; margin: 6px 0 14px 0; font-size: 0.88rem; cursor: pointer; }',
            '.ss-actions { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }',
            '.ss-btn { border: 1px solid transparent; border-radius: 6px; padding: 9px 14px; font-size: 0.9rem; font-weight: 600; cursor: pointer; display: inline-flex; align-items: center; gap: 6px; }',
            '.ss-btn-primary { background: #00a4dc; color: #fff; }',
            '.ss-btn-primary:hover { background: #00b8f5; }',
            '.ss-btn-primary:disabled { opacity: 0.55; cursor: default; }',
            '.ss-btn-secondary { background: rgba(255,255,255,0.08); color: #f3f4f6; border-color: rgba(255,255,255,0.14); }',
            '.ss-btn-secondary:hover { background: rgba(255,255,255,0.14); }',
            '.ss-btn-danger { background: rgba(220,38,38,0.18); color: #fca5a5; border-color: rgba(220,38,38,0.45); }',
            '.ss-btn-danger:hover { background: rgba(220,38,38,0.3); }',
            '.ss-result { margin-top: 14px; background: rgba(0,164,220,0.12); border: 1px solid rgba(0,164,220,0.42); border-radius: 8px; padding: 12px; }',
            '.ss-result.ss-warn { background: rgba(245,158,11,0.14); border-color: rgba(245,158,11,0.45); }',
            '.ss-result code { display: block; word-break: break-all; background: rgba(0,0,0,0.35); padding: 8px 10px; border-radius: 6px; margin: 8px 0; font-size: 0.86rem; user-select: all; }',
            '.ss-note { font-size: 0.82rem; color: #cbd5e1; margin-bottom: 10px; line-height: 1.4; }',
            '.ss-err { margin-top: 10px; padding: 9px 11px; border-radius: 6px; background: rgba(220,38,38,0.18); border: 1px solid rgba(220,38,38,0.45); color: #fecaca; font-size: 0.86rem; }',
            '.ss-share-row { display: flex; justify-content: space-between; align-items: center; gap: 10px; padding: 10px 0; border-bottom: 1px solid rgba(255,255,255,0.08); }',
            '.ss-share-row:last-child { border-bottom: none; }',
            '.ss-badge { display: inline-block; padding: 2px 8px; border-radius: 999px; font-size: 0.74rem; font-weight: 700; margin-left: 6px; }',
            '.ss-badge-Waiting { background: #1d4ed8; color: #fff; }',
            '.ss-badge-Active { background: #15803d; color: #fff; }',
            '.ss-badge-Ended, .ss-badge-Expired { background: #4b5563; color: #e5e7eb; }',
            '.ss-badge-Revoked { background: #b91c1c; color: #fff; }',
            '.ss-browse-btn { cursor: pointer; }',
            '.ss-osd-btn { cursor: pointer; }',
            '.ss-user-edit-perm {',
            '  margin: 0.9em 0; padding: 0.85em 1em; border-radius: 8px;',
            '  background: rgba(0, 164, 220, 0.08); border: 1px solid rgba(0, 164, 220, 0.3);',
            '}',
            '.ss-user-edit-label {',
            '  display: flex; align-items: center; gap: 0.65em; cursor: pointer;',
            '  font-weight: 600; font-size: 0.98em; color: inherit; user-select: none;',
            '}',
            '.ss-user-edit-checkbox {',
            '  width: 18px; height: 18px; margin: 0; accent-color: #00a4dc;',
            '  cursor: pointer; flex-shrink: 0;',
            '}',
            '.ss-user-edit-checkbox:disabled { cursor: not-allowed; opacity: 0.7; }',
            '.ss-user-edit-status {',
            '  font-size: 0.8em; font-weight: 600; margin-left: auto;',
            '  padding: 2px 8px; border-radius: 999px;',
            '}',
            '.ss-user-edit-status-ok { background: rgba(21, 128, 61, 0.25); color: #86efac; }',
            '.ss-user-edit-status-info { background: rgba(0, 164, 220, 0.2); color: #7dd3fc; }',
            '.ss-user-edit-status-err { background: rgba(220, 38, 38, 0.25); color: #fca5a5; }',
            '.ss-user-edit-desc { margin: 0.45em 0 0 1.85em; font-size: 0.86em; opacity: 0.8; line-height: 1.4; }'
        ].join('\n');
        document.head.appendChild(style);
    }

    function removeInjectedUi() {
        document.querySelectorAll('.ss-browse-btn, .ss-detail-btn, .ss-osd-btn, .ss-menu-btn, .ss-user-edit-perm').forEach(function (el) {
            el.remove();
        });
    }

    function formatItemTitle(item) {
        if (!item) return 'Media Item';
        let label = item.Name || item.name || 'Untitled';
        const seriesName = item.SeriesName || item.seriesName;
        const type = (item.Type || item.type || '').toLowerCase();
        const season = item.SeasonNumber != null ? item.SeasonNumber : item.ParentIndexNumber;
        const episode = item.EpisodeNumber != null ? item.EpisodeNumber : item.IndexNumber;
        const year = item.ProductionYear || item.productionYear;

        if (seriesName && type === 'episode') {
            const se = (season != null && episode != null)
                ? 'S' + String(season).padStart(2, '0') + 'E' + String(episode).padStart(2, '0') + ' - '
                : '';
            label = seriesName + ': ' + se + label;
        } else if (seriesName && type === 'season') {
            label = seriesName + ' - ' + label;
        }
        if (year) {
            label += ' (' + year + ')';
        }
        return label;
    }

    function extractItemFromElement(el) {
        if (!el) return null;
        const container = el.closest('[data-id]');
        if (!container) return null;
        const id = container.getAttribute('data-id');
        if (!id) return null;

        let type = container.getAttribute('data-type') || container.getAttribute('data-itemtype') || '';
        if (!type) {
            const innerTyped = container.querySelector('[data-type]');
            if (innerTyped) {
                type = innerTyped.getAttribute('data-type') || '';
            }
        }

        let name = container.getAttribute('data-name') || container.getAttribute('title') || '';
        if (!name) {
            const nameEl = container.querySelector('.cardText-first a, .cardText-first, .listItemBodyText, .itemName');
            if (nameEl) {
                name = (nameEl.textContent || '').trim();
            }
        }

        return { Id: id, Name: name || 'Selected Item', Type: type };
    }

    function getDetailPageItemId() {
        const sources = [window.location.hash || '', window.location.search || ''];
        for (let i = 0; i < sources.length; i++) {
            const qIdx = sources[i].indexOf('?');
            if (qIdx < 0) continue;
            const params = new URLSearchParams(sources[i].slice(qIdx + 1));
            const id = params.get('id');
            if (id) return id;
        }
        return null;
    }

    function fetchItemMetadata(itemId) {
        if (!itemId) return Promise.resolve(null);
        if (itemMetadataCache.has(itemId)) {
            return Promise.resolve(itemMetadataCache.get(itemId));
        }
        const client = getApiClient();
        if (!client || typeof client.getItem !== 'function') {
            return Promise.resolve(null);
        }
        const userId = client.getCurrentUserId();
        if (!userId) return Promise.resolve(null);

        return client.getItem(userId, itemId).then(function (item) {
            if (item) {
                itemMetadataCache.set(itemId, item);
            }
            return item;
        }).catch(function () {
            return null;
        });
    }

    function closeModal() {
        const existing = document.getElementById(MODAL_ID);
        if (existing) {
            existing.remove();
        }
    }

    function openShareModal(itemsOrItem, options) {
        if (!permissions || !permissions.CanCreateShares) {
            return;
        }

        ensureStyles();
        closeModal();

        const candidates = Array.isArray(itemsOrItem) ? itemsOrItem.filter(Boolean) : [itemsOrItem].filter(Boolean);
        let selectedIdx = 0;
        let lastCreatedShare = null;

        const host = document.fullscreenElement || document.body;
        const backdrop = document.createElement('div');
        backdrop.id = MODAL_ID;
        backdrop.className = 'ss-modal-backdrop';

        const defaultHours = (permissions && permissions.DefaultExpirationHours) || 4;
        const maxHours = (permissions && permissions.MaxExpirationHours) || 48;
        const defaultIdle = (permissions && permissions.IdleTimeoutMinutes) || 45;
        const allowDownloads = !!(permissions && permissions.AllowDownloads);

        backdrop.innerHTML = [
            '<div class="ss-modal" role="dialog" aria-modal="true" aria-label="Single-Session Share">',
            '  <div class="ss-modal-header">',
            '    <h3 class="ss-modal-title"><span class="material-icons share" aria-hidden="true"></span><span>Single-Session Share</span></h3>',
            '    <button type="button" class="ss-modal-close" aria-label="Close"><span class="material-icons close" aria-hidden="true"></span></button>',
            '  </div>',
            '  <div class="ss-tabs">',
            '    <button type="button" class="ss-tab active" data-tab="create">Create Link</button>',
            '    <button type="button" class="ss-tab" data-tab="list">My Shares</button>',
            '  </div>',
            '  <div class="ss-pane" data-pane="create">',
            '    <div id="ssModalItemBox" class="ss-item-box"></div>',
            '    <div class="ss-grid">',
            '      <div class="ss-field">',
            '        <label for="ssModalHours">Expires in (hours)</label>',
            '        <input id="ssModalHours" type="number" min="1" max="' + maxHours + '" value="' + defaultHours + '" />',
            '      </div>',
            '      <div class="ss-field">',
            '        <label for="ssModalIdle">Idle timeout (minutes)</label>',
            '        <input id="ssModalIdle" type="number" min="5" max="1440" value="' + defaultIdle + '" />',
            '      </div>',
            '    </div>',
            '    <div class="ss-field">',
            '      <label for="ssModalPin">Optional Passcode / PIN</label>',
            '      <input id="ssModalPin" type="text" placeholder="Leave blank for no passcode" autocomplete="off" />',
            '    </div>',
            allowDownloads
                ? '    <label class="ss-check"><input id="ssModalDownload" type="checkbox" /><span>Allow guest to download file</span></label>'
                : '',
            '    <div class="ss-actions">',
            '      <button id="ssModalCreateBtn" type="button" class="ss-btn ss-btn-primary">',
            '        <span class="material-icons link" aria-hidden="true"></span><span>Create &amp; Copy Share Link</span>',
            '      </button>',
            '    </div>',
            '    <div id="ssModalError" class="ss-err" style="display:none;"></div>',
            '    <div id="ssModalResult" class="ss-result" style="display:none;">',
            '      <strong id="ssModalResultTitle">Share Link Ready</strong>',
            '      <code id="ssModalResultUrl"></code>',
            '      <div id="ssModalResultNote" class="ss-note"></div>',
            '      <div class="ss-actions">',
            '        <button id="ssModalCopyBtn" type="button" class="ss-btn ss-btn-primary">Copy Link</button>',
            '        <button id="ssModalCopyLocalBtn" type="button" class="ss-btn ss-btn-secondary" style="display:none;">Copy Local LAN Link</button>',
            '        <button id="ssModalRevokeBtn" type="button" class="ss-btn ss-btn-danger">Revoke</button>',
            '      </div>',
            '    </div>',
            '  </div>',
            '  <div class="ss-pane" data-pane="list" style="display:none;">',
            '    <div id="ssModalSharesList" class="ss-item-meta">Loading your shares...</div>',
            '  </div>',
            '</div>'
        ].join('\n');

        host.appendChild(backdrop);

        const itemBox = backdrop.querySelector('#ssModalItemBox');
        const createBtn = backdrop.querySelector('#ssModalCreateBtn');
        const errorBox = backdrop.querySelector('#ssModalError');
        const resultBox = backdrop.querySelector('#ssModalResult');
        const resultTitle = backdrop.querySelector('#ssModalResultTitle');
        const resultUrl = backdrop.querySelector('#ssModalResultUrl');
        const resultNote = backdrop.querySelector('#ssModalResultNote');
        const copyBtn = backdrop.querySelector('#ssModalCopyBtn');
        const copyLocalBtn = backdrop.querySelector('#ssModalCopyLocalBtn');
        const revokeBtn = backdrop.querySelector('#ssModalRevokeBtn');
        const sharesListEl = backdrop.querySelector('#ssModalSharesList');

        function renderSelectedCandidate() {
            if (candidates.length === 0) {
                itemBox.innerHTML = '<div class="ss-item-name">No active playable item detected</div><div class="ss-item-meta">' +
                    escapeHtml((options && options.emptyMessage) || 'Start playback or select a movie, series, season, or episode to share.') + '</div>';
                createBtn.disabled = true;
                return;
            }

            const item = candidates[selectedIdx] || candidates[0];
            createBtn.disabled = false;
            let html = '<div class="ss-item-name">' + escapeHtml(formatItemTitle(item)) + '</div>' +
                '<div class="ss-item-meta">' + escapeHtml(item.Type || 'Media') +
                (item.DeviceName ? ' &bull; Playing on ' + escapeHtml(item.DeviceName) : '') + '</div>';

            if (candidates.length > 1) {
                html += '<div class="ss-switcher">';
                candidates.forEach(function (c, idx) {
                    const pillLabel = (c.Type === 'Series')
                        ? 'Entire Series'
                        : (c.Type === 'Episode' ? 'This Episode' : (c.Type || ('Option ' + (idx + 1))));
                    html += '<button type="button" class="ss-pill-btn' + (idx === selectedIdx ? ' active' : '') + '" data-idx="' + idx + '">' +
                        escapeHtml(pillLabel) + '</button>';
                });
                html += '</div>';
            }

            itemBox.innerHTML = html;
            itemBox.querySelectorAll('.ss-pill-btn').forEach(function (btn) {
                btn.addEventListener('click', function () {
                    selectedIdx = parseInt(btn.getAttribute('data-idx'), 10) || 0;
                    resultBox.style.display = 'none';
                    errorBox.style.display = 'none';
                    renderSelectedCandidate();
                });
            });
        }

        function loadMyShares() {
            sharesListEl.innerHTML = '<div class="ss-item-meta">Loading your shares...</div>';
            apiFetch('SingleShare/Api/Shares', { method: 'GET' })
                .then(function (shares) {
                    if (!shares || shares.length === 0) {
                        sharesListEl.innerHTML = '<div class="ss-item-meta">You have no shares yet.</div>';
                        return;
                    }
                    sharesListEl.innerHTML = '';
                    shares.forEach(function (s) {
                        const row = document.createElement('div');
                        row.className = 'ss-share-row';
                        const exp = new Date(s.EffectiveExpiresAtUtc).toLocaleString();
                        row.innerHTML =
                            '<div>' +
                            '  <div><strong>' + escapeHtml(s.ItemName) + '</strong><span class="ss-badge ss-badge-' + escapeHtml(s.Status) + '">' + escapeHtml(s.Status) + '</span></div>' +
                            '  <div class="ss-item-meta">' + escapeHtml(s.ItemType) + ' &bull; Expires ' + escapeHtml(exp) + '</div>' +
                            '</div>' +
                            '<div class="ss-actions"></div>';
                        const actions = row.querySelector('.ss-actions');
                        if (s.Status === 'Waiting') {
                            const cBtn = document.createElement('button');
                            cBtn.type = 'button';
                            cBtn.className = 'ss-btn ss-btn-secondary';
                            cBtn.textContent = 'Copy';
                            cBtn.addEventListener('click', function () {
                                copyTextToClipboard(s.ShareUrl).then(function (ok) {
                                    cBtn.textContent = ok ? 'Copied!' : 'Copy';
                                    setTimeout(function () { cBtn.textContent = 'Copy'; }, 1600);
                                });
                            });
                            actions.appendChild(cBtn);
                        }
                        if (s.Status === 'Waiting' || s.Status === 'Active') {
                            const rBtn = document.createElement('button');
                            rBtn.type = 'button';
                            rBtn.className = 'ss-btn ss-btn-danger';
                            rBtn.textContent = 'Revoke';
                            rBtn.addEventListener('click', function () {
                                apiFetch('SingleShare/Api/Shares/' + s.Id, { method: 'DELETE' })
                                    .then(loadMyShares)
                                    .catch(function (err) {
                                        sharesListEl.innerHTML = '<div class="ss-err">' + escapeHtml(err.message) + '</div>';
                                    });
                            });
                            actions.appendChild(rBtn);
                        }
                        sharesListEl.appendChild(row);
                    });
                })
                .catch(function (err) {
                    sharesListEl.innerHTML = '<div class="ss-err">' + escapeHtml(err.message) + '</div>';
                });
        }

        backdrop.querySelectorAll('.ss-tab').forEach(function (tab) {
            tab.addEventListener('click', function () {
                const target = tab.getAttribute('data-tab');
                backdrop.querySelectorAll('.ss-tab').forEach(function (t) {
                    t.classList.toggle('active', t === tab);
                });
                backdrop.querySelectorAll('.ss-pane').forEach(function (p) {
                    p.style.display = p.getAttribute('data-pane') === target ? 'block' : 'none';
                });
                if (target === 'list') {
                    loadMyShares();
                }
            });
        });

        createBtn.addEventListener('click', function () {
            const item = candidates[selectedIdx];
            if (!item || !item.Id) return;

            errorBox.style.display = 'none';
            createBtn.disabled = true;

            const hours = parseInt(backdrop.querySelector('#ssModalHours').value, 10) || defaultHours;
            const idle = parseInt(backdrop.querySelector('#ssModalIdle').value, 10) || defaultIdle;
            const pinVal = (backdrop.querySelector('#ssModalPin').value || '').trim();
            const dlCheckbox = backdrop.querySelector('#ssModalDownload');

            apiFetch('SingleShare/Api/Shares', {
                method: 'POST',
                body: JSON.stringify({
                    ItemId: item.Id,
                    ExpirationHours: hours,
                    IdleTimeoutMinutes: idle,
                    Pin: pinVal || null,
                    AllowDownload: !!(dlCheckbox && dlCheckbox.checked)
                })
            }).then(function (share) {
                createBtn.disabled = false;
                lastCreatedShare = share;
                resultUrl.textContent = share.ShareUrl;
                resultBox.classList.toggle('ss-warn', !!share.IsLocalAddress);
                resultBox.style.display = 'block';
                copyLocalBtn.style.display = share.LocalShareUrl ? 'inline-flex' : 'none';

                if (share.IsLocalAddress) {
                    resultNote.textContent = 'Warning: Only a local network address could be resolved. Ask an admin to set a Public Base URL in Single Session Share settings to share outside your LAN.';
                } else if (share.PublicUrlSource === 'DetectedPublicIp') {
                    resultNote.textContent = 'Public link created using your server\'s external IP — ready to share with anyone.';
                } else {
                    resultNote.textContent = 'Public single-session link ready to share with anyone. The first viewer locks the session.';
                }

                copyTextToClipboard(share.ShareUrl).then(function (copied) {
                    resultTitle.textContent = copied ? 'Share Link Copied to Clipboard!' : 'Share Link Ready';
                });
            }).catch(function (err) {
                createBtn.disabled = false;
                errorBox.textContent = err.message || 'Unable to create share link.';
                errorBox.style.display = 'block';
            });
        });

        copyBtn.addEventListener('click', function () {
            if (!lastCreatedShare) return;
            copyTextToClipboard(lastCreatedShare.ShareUrl).then(function (ok) {
                copyBtn.textContent = ok ? 'Copied!' : 'Copy Link';
                setTimeout(function () { copyBtn.textContent = 'Copy Link'; }, 1600);
            });
        });

        copyLocalBtn.addEventListener('click', function () {
            if (!lastCreatedShare || !lastCreatedShare.LocalShareUrl) return;
            copyTextToClipboard(lastCreatedShare.LocalShareUrl).then(function (ok) {
                copyLocalBtn.textContent = ok ? 'Copied LAN Link!' : 'Copy Local LAN Link';
                setTimeout(function () { copyLocalBtn.textContent = 'Copy Local LAN Link'; }, 1600);
            });
        });

        revokeBtn.addEventListener('click', function () {
            if (!lastCreatedShare) return;
            apiFetch('SingleShare/Api/Shares/' + lastCreatedShare.Id, { method: 'DELETE' })
                .then(function () {
                    lastCreatedShare = null;
                    resultBox.style.display = 'none';
                })
                .catch(function (err) {
                    errorBox.textContent = err.message || 'Unable to revoke share.';
                    errorBox.style.display = 'block';
                });
        });

        function onKeyDown(e) {
            if (e.key === 'Escape') {
                e.stopPropagation();
                cleanup();
            }
        }

        function cleanup() {
            document.removeEventListener('keydown', onKeyDown, true);
            closeModal();
        }

        backdrop.querySelector('.ss-modal-close').addEventListener('click', cleanup);
        backdrop.addEventListener('click', function (e) {
            if (e.target === backdrop) {
                cleanup();
            }
        });
        document.addEventListener('keydown', onKeyDown, true);

        renderSelectedCandidate();
    }

    function openShareForItem(item) {
        if (!item || !item.Id) return;
        // Enrich metadata asynchronously if name/type looks sparse
        if (!item.Name || item.Name === 'Selected Item' || !item.Type) {
            fetchItemMetadata(item.Id).then(function (full) {
                openShareModal(full || item);
            });
        } else {
            openShareModal(item);
        }
    }

    function openShareForNowPlaying() {
        apiFetch('SingleShare/Api/NowPlaying', { method: 'GET' })
            .then(function (items) {
                if (items && items.length > 0) {
                    openShareModal(items);
                    return;
                }

                // Fallback: try detail/URL id if session hasn't reported playback yet
                const fallbackId = getDetailPageItemId();
                if (fallbackId) {
                    fetchItemMetadata(fallbackId).then(function (meta) {
                        if (meta && isShareableType(meta.Type)) {
                            openShareModal([meta]);
                        } else {
                            openShareModal([], { emptyMessage: 'Playback session is still starting. Wait a moment and click Share again.' });
                        }
                    });
                } else {
                    openShareModal([], { emptyMessage: 'No active video playback session was found yet. Wait a second after starting playback and try again.' });
                }
            })
            .catch(function (err) {
                openShareModal([], { emptyMessage: err.message || 'Unable to load currently playing item.' });
            });
    }

    function stopEventAndRun(e, fn) {
        e.preventDefault();
        e.stopPropagation();
        if (typeof e.stopImmediatePropagation === 'function') {
            e.stopImmediatePropagation();
        }
        fn();
    }

    function injectBrowseCards() {
        // 1. Media cards in browse grids, home screen rows, search results
        const cards = document.querySelectorAll('.card[data-id]');
        cards.forEach(function (card) {
            const type = card.getAttribute('data-type');
            if (!isShareableType(type)) return;

            const overlayBar = card.querySelector('.cardOverlayButton-br');
            if (!overlayBar || overlayBar.querySelector('.ss-browse-btn')) return;

            const item = extractItemFromElement(card);
            if (!item || !item.Id) return;

            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'cardOverlayButton cardOverlayButton-hover itemAction paper-icon-button-light ss-browse-btn';
            btn.title = 'Share Single-Session Link';
            btn.setAttribute('aria-label', 'Share Single-Session Link');
            btn.innerHTML = '<span class="material-icons cardOverlayButtonIcon share" aria-hidden="true"></span>';

            btn.addEventListener('pointerdown', function (e) { e.stopPropagation(); });
            btn.addEventListener('mousedown', function (e) { e.stopPropagation(); });
            btn.addEventListener('click', function (e) {
                stopEventAndRun(e, function () { openShareForItem(item); });
            });

            const menuBtn = overlayBar.querySelector('[data-action="menu"]');
            if (menuBtn && menuBtn.parentNode === overlayBar) {
                overlayBar.insertBefore(btn, menuBtn);
            } else {
                overlayBar.appendChild(btn);
            }
        });

        // 2. List rows (Episodes list on Series/Season pages, List view in libraries)
        const listItems = document.querySelectorAll('.listItem[data-id]');
        listItems.forEach(function (row) {
            if (row.closest('.actionSheet') || row.querySelector('.ss-browse-btn')) return;
            const type = row.getAttribute('data-type');
            if (!isShareableType(type)) return;

            const item = extractItemFromElement(row);
            if (!item || !item.Id) return;

            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'paper-icon-button-light listItemButton itemAction ss-browse-btn';
            btn.title = 'Share Single-Session Link';
            btn.setAttribute('aria-label', 'Share Single-Session Link');
            btn.innerHTML = '<span class="material-icons share" aria-hidden="true"></span>';

            btn.addEventListener('pointerdown', function (e) { e.stopPropagation(); });
            btn.addEventListener('mousedown', function (e) { e.stopPropagation(); });
            btn.addEventListener('click', function (e) {
                stopEventAndRun(e, function () { openShareForItem(item); });
            });

            const menuBtn = row.querySelector('.listItemButton[data-action="menu"], [data-action="menu"]');
            if (menuBtn && menuBtn.parentNode) {
                menuBtn.parentNode.insertBefore(btn, menuBtn);
            } else {
                row.appendChild(btn);
            }
        });
    }

    function injectDetailPageButton() {
        const itemId = getDetailPageItemId();
        if (!itemId) return;

        const detailPages = document.querySelectorAll('.itemDetailPage:not(.hide) .mainDetailButtons, .detailPageWrapperContainer .mainDetailButtons');
        detailPages.forEach(function (bar) {
            if (bar.getAttribute('data-ss-item-id') === itemId && bar.querySelector('.ss-detail-btn')) {
                return;
            }
            if (bar.getAttribute('data-ss-pending') === itemId) {
                return;
            }
            bar.setAttribute('data-ss-pending', itemId);

            fetchItemMetadata(itemId).then(function (item) {
                bar.removeAttribute('data-ss-pending');
                if (!item || !isShareableType(item.Type)) {
                    const stale = bar.querySelector('.ss-detail-btn');
                    if (stale) stale.remove();
                    return;
                }

                // Remove any button left over from a previously viewed item on the same DOM page
                bar.querySelectorAll('.ss-detail-btn').forEach(function (old) { old.remove(); });
                bar.setAttribute('data-ss-item-id', itemId);

                const btn = document.createElement('button');
                btn.type = 'button';
                btn.className = 'button-flat btnDetailShare detailButton emby-button ss-detail-btn';
                btn.title = 'Share Single-Session Link';
                btn.setAttribute('aria-label', 'Share Single-Session Link');
                btn.innerHTML = '<div class="detailButton-content"><span class="material-icons detailButton-icon share" aria-hidden="true"></span></div>';

                btn.addEventListener('click', function (e) {
                    stopEventAndRun(e, function () { openShareModal(item); });
                });

                const moreBtn = bar.querySelector('.btnMoreCommands, [data-action="menu"]');
                if (moreBtn && moreBtn.parentNode === bar) {
                    bar.insertBefore(btn, moreBtn);
                } else {
                    bar.appendChild(btn);
                }
            });
        });
    }

    function injectActionSheetMenuItem() {
        const sheets = document.querySelectorAll('.actionSheet.opened, .actionSheet:not(.hide)');
        sheets.forEach(function (sheet) {
            if (sheet.querySelector('.ss-menu-btn')) return;

            const content = sheet.querySelector('.actionSheetScroller, .actionSheetContent');
            if (!content) return;

            // Only inject into item action sheets when we have a recent shareable item context
            if (!lastMenuContext || (Date.now() - lastMenuContext.timestamp) > 4000) {
                return;
            }
            const ctxItem = lastMenuContext.item;
            if (!ctxItem || !ctxItem.Id || !isShareableType(ctxItem.Type)) {
                return;
            }

            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'listItem listItem-button actionSheetMenuItem emby-button ss-menu-btn';
            btn.innerHTML =
                '<span class="actionsheetMenuItemIcon listItemIcon listItemIcon-transparent material-icons share" aria-hidden="true"></span>' +
                '<div class="listItemBody actionsheetListItemBody"><div class="listItemBodyText actionSheetItemText">Share Single-Session Link</div></div>';

            btn.addEventListener('click', function (e) {
                stopEventAndRun(e, function () {
                    // Close the Jellyfin actionSheet cleanly
                    const backdrop = document.querySelector('.dialogBackdropOpened, .dialogBackdrop');
                    if (backdrop) {
                        backdrop.click();
                    } else {
                        document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
                    }
                    setTimeout(function () {
                        openShareForItem(ctxItem);
                    }, 30);
                });
            });

            content.appendChild(btn);
        });
    }

    function injectPlayerOsdButton() {
        // 1. Primary Video Player OSD bottom controls
        const osdContainers = document.querySelectorAll('.videoOsdBottom .buttons');
        osdContainers.forEach(function (buttonsRow) {
            if (buttonsRow.querySelector('.ss-osd-btn')) return;

            // Prefer the main control row containing playback/subtitle/settings/fullscreen controls
            const anchor = buttonsRow.querySelector('.btnVideoOsdSettings, .btnFullscreen, .btnSubtitles, .btnAudio, .btnPip');
            if (!anchor && osdContainers.length > 1) {
                return;
            }

            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'paper-icon-button-light autoSize ss-osd-btn';
            btn.title = 'Share Single-Session Link';
            btn.setAttribute('aria-label', 'Share Single-Session Link');
            btn.innerHTML = '<span class="xlargePaperIconButton material-icons share" aria-hidden="true"></span>';

            btn.addEventListener('pointerdown', function (e) { e.stopPropagation(); });
            btn.addEventListener('mousedown', function (e) { e.stopPropagation(); });
            btn.addEventListener('click', function (e) {
                stopEventAndRun(e, openShareForNowPlaying);
            });

            if (anchor && anchor.parentNode === buttonsRow) {
                buttonsRow.insertBefore(btn, anchor);
            } else {
                buttonsRow.appendChild(btn);
            }
        });

        // 2. Mini Now-Playing bar if present
        const nowPlayingRight = document.querySelector('.nowPlayingBar .nowPlayingBarRight');
        if (nowPlayingRight && !nowPlayingRight.querySelector('.ss-osd-btn')) {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'paper-icon-button-light ss-osd-btn';
            btn.title = 'Share Currently Playing';
            btn.setAttribute('aria-label', 'Share Currently Playing');
            btn.innerHTML = '<span class="material-icons share" aria-hidden="true"></span>';
            btn.addEventListener('click', function (e) {
                stopEventAndRun(e, openShareForNowPlaying);
            });
            nowPlayingRight.insertBefore(btn, nowPlayingRight.firstChild);
        }
    }

    function getEditedUserIdFromLocation() {
        const candidates = [window.location.hash || '', (window.location.pathname || '') + (window.location.search || '')];
        for (let i = 0; i < candidates.length; i++) {
            const loc = candidates[i];
            if (!/(?:dashboard\/users\/(?:profile|edit)|useredit(?:\.html)?)/i.test(loc)) {
                continue;
            }
            const qIdx = loc.indexOf('?');
            if (qIdx < 0) continue;
            const params = new URLSearchParams(loc.slice(qIdx + 1));
            const rawId = (params.get('userId') || params.get('id') || '').trim();
            if (/^[0-9a-f]{32}$/i.test(rawId) || /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(rawId)) {
                return rawId;
            }
        }
        return null;
    }

    function findUserEditorForm() {
        const directForms = document.querySelectorAll('.editUserProfileForm, #editUserPage:not(.hide) form, .userEditPage:not(.hide) form');
        for (let i = 0; i < directForms.length; i++) {
            const f = directForms[i];
            if (!f.closest('.hide')) {
                return f;
            }
        }

        // Fallback for MUI / React dashboard user edit forms
        const allForms = document.querySelectorAll('form');
        for (let i = 0; i < allForms.length; i++) {
            const f = allForms[i];
            if (f.closest('.hide') || f.id === 'SingleShareConfigForm') continue;
            if (f.querySelector('.chkIsAdmin, .chkEnableContentDownloading, .chkEnablePublicSharing, .chkRemoteAccess, input[name*="IsAdministrator"], input[name*="EnableContentDownloading"]')) {
                return f;
            }
        }
        return null;
    }

    function findUserEditorInsertionAnchor(form) {
        const preferredInputs = form.querySelectorAll('.chkEnablePublicSharing, .chkEnableContentDownloading, .chkRemoteAccess, .chkIsAdmin');
        for (let i = 0; i < preferredInputs.length; i++) {
            const container = preferredInputs[i].closest('.checkboxContainer, .MuiFormControlLabel-root, label');
            if (container && container.parentNode) {
                return { parent: container.parentNode, afterNode: container };
            }
        }

        const anyCheckboxContainer = form.querySelectorAll('.checkboxContainer, .MuiFormControlLabel-root');
        if (anyCheckboxContainer.length > 0) {
            const last = anyCheckboxContainer[anyCheckboxContainer.length - 1];
            if (last && last.parentNode) {
                return { parent: last.parentNode, afterNode: last };
            }
        }

        const submitBtn = form.querySelector('button[type="submit"]');
        if (submitBtn && submitBtn.parentNode) {
            return { parent: submitBtn.parentNode, beforeNode: submitBtn };
        }

        return { parent: form, afterNode: null };
    }

    function injectAdminUserEditorCheckbox() {
        if (!permissions || !permissions.IsAdministrator) {
            return;
        }

        const editedUserId = getEditedUserIdFromLocation();
        if (!editedUserId) {
            return;
        }

        const form = findUserEditorForm();
        if (!form) {
            return;
        }

        ensureStyles();

        let container = form.querySelector('.ss-user-edit-perm');
        if (container && container.getAttribute('data-ss-user-id') === editedUserId) {
            return;
        }

        if (!container) {
            container = document.createElement('div');
            container.className = 'checkboxContainer checkboxContainer-withDescription ss-user-edit-perm';
            container.innerHTML =
                '<label class="ss-user-edit-label">' +
                '  <input type="checkbox" class="ss-user-edit-checkbox" disabled />' +
                '  <span>Allow Single Session Share links</span>' +
                '  <span class="ss-user-edit-status ss-user-edit-status-info">Loading...</span>' +
                '</label>' +
                '<div class="ss-user-edit-desc">Allow this user to create temporary single-session share links directly from browse lists, item pages, and the video player.</div>';

            const anchor = findUserEditorInsertionAnchor(form);
            if (anchor.beforeNode) {
                anchor.parent.insertBefore(container, anchor.beforeNode);
            } else if (anchor.afterNode && anchor.afterNode.nextSibling) {
                anchor.parent.insertBefore(container, anchor.afterNode.nextSibling);
            } else {
                anchor.parent.appendChild(container);
            }
        }

        container.setAttribute('data-ss-user-id', editedUserId);
        const checkbox = container.querySelector('.ss-user-edit-checkbox');
        const statusEl = container.querySelector('.ss-user-edit-status');
        const descEl = container.querySelector('.ss-user-edit-desc');

        let lastSavedValue = null;
        let saveClearTimer = null;

        function setStatus(text, kind) {
            if (saveClearTimer) {
                clearTimeout(saveClearTimer);
                saveClearTimer = null;
            }
            if (!text) {
                statusEl.textContent = '';
                statusEl.style.display = 'none';
                return;
            }
            statusEl.textContent = text;
            statusEl.className = 'ss-user-edit-status ss-user-edit-status-' + (kind || 'info');
            statusEl.style.display = 'inline-block';
        }

        function persistPermission(desiredValue) {
            if (checkbox.disabled) return;
            setStatus('Saving...', 'info');
            apiFetch('SingleShare/Api/Users/' + encodeURIComponent(editedUserId) + '/Permission', {
                method: 'PUT',
                body: JSON.stringify({ CanCreateShares: !!desiredValue })
            }).then(function (updated) {
                if (container.getAttribute('data-ss-user-id') !== editedUserId) return;
                lastSavedValue = !!(updated && updated.CanCreateShares);
                checkbox.checked = lastSavedValue;
                setStatus('Saved', 'ok');
                saveClearTimer = setTimeout(function () {
                    setStatus('', 'info');
                }, 2500);
            }).catch(function (err) {
                if (container.getAttribute('data-ss-user-id') !== editedUserId) return;
                if (lastSavedValue !== null) {
                    checkbox.checked = lastSavedValue;
                }
                setStatus((err && err.message) || 'Save failed', 'err');
            });
        }

        checkbox.disabled = true;
        setStatus('Loading...', 'info');

        // Replace listener cleanly when switching between users on a reused DOM form
        checkbox.onchange = function () {
            persistPermission(checkbox.checked);
        };

        if (!form.getAttribute('data-ss-submit-hooked')) {
            form.setAttribute('data-ss-submit-hooked', '1');
            form.addEventListener('submit', function () {
                const activeRow = form.querySelector('.ss-user-edit-perm');
                if (!activeRow) return;
                const activeUserId = activeRow.getAttribute('data-ss-user-id');
                const activeCb = activeRow.querySelector('.ss-user-edit-checkbox');
                if (!activeUserId || !activeCb || activeCb.disabled) return;
                apiFetch('SingleShare/Api/Users/' + encodeURIComponent(activeUserId) + '/Permission', {
                    method: 'PUT',
                    body: JSON.stringify({ CanCreateShares: !!activeCb.checked })
                }).catch(function () {});
            }, true);
        }

        apiFetch('SingleShare/Api/Users/' + encodeURIComponent(editedUserId) + '/Permission', { method: 'GET' })
            .then(function (info) {
                if (container.getAttribute('data-ss-user-id') !== editedUserId) return;
                if (!info) return;

                lastSavedValue = !!info.CanCreateShares;
                checkbox.checked = lastSavedValue;

                if (info.IsAdministrator) {
                    checkbox.checked = true;
                    checkbox.disabled = true;
                    setStatus('Admin (always allowed)', 'info');
                    descEl.textContent = 'Administrators always have permission to create single-session share links.';
                } else if (!info.PluginEnabled) {
                    checkbox.disabled = true;
                    setStatus('Plugin disabled', 'err');
                    descEl.textContent = 'Single Session Sharing is currently disabled globally in plugin settings.';
                } else {
                    checkbox.disabled = false;
                    setStatus('', 'info');
                    descEl.textContent = 'Allow this user to create temporary single-session share links directly from browse lists, item pages, and the video player.';
                }
            })
            .catch(function (err) {
                if (container.getAttribute('data-ss-user-id') !== editedUserId) return;
                checkbox.disabled = true;
                setStatus((err && err.message) || 'Unavailable', 'err');
            });
    }

    function runDomScan() {
        scanScheduled = false;
        if (!permissions) {
            return;
        }
        if (permissions.IsAdministrator) {
            injectAdminUserEditorCheckbox();
        }
        if (!permissions.CanCreateShares) {
            return;
        }
        if (permissions.EnableBrowseShareButtons) {
            injectBrowseCards();
            injectDetailPageButton();
            injectActionSheetMenuItem();
        }
        if (permissions.EnablePlayerShareButton) {
            injectPlayerOsdButton();
        }
    }

    function scheduleDomScan() {
        if (scanScheduled || !permissions || (!permissions.CanCreateShares && !permissions.IsAdministrator)) {
            return;
        }
        scanScheduled = true;
        window.requestAnimationFrame(runDomScan);
    }

    function refreshPermissions(force) {
        const authKey = getAuthKey();
        if (!authKey) {
            if (currentAuthKey !== null) {
                currentAuthKey = null;
                permissions = null;
                removeInjectedUi();
            }
            return;
        }

        const now = Date.now();
        if (!force && authKey === currentAuthKey && (now - lastPermissionsCheckMs) < 120000) {
            return;
        }
        if (permissionsFetchInFlight) {
            return;
        }

        permissionsFetchInFlight = true;
        currentAuthKey = authKey;

        apiFetch('SingleShare/Api/Permissions', { method: 'GET' })
            .then(function (perms) {
                permissionsFetchInFlight = false;
                lastPermissionsCheckMs = Date.now();
                permissions = perms;
                if (!perms || (!perms.CanCreateShares && !perms.IsAdministrator)) {
                    removeInjectedUi();
                    return;
                }
                scheduleDomScan();
            })
            .catch(function () {
                permissionsFetchInFlight = false;
                lastPermissionsCheckMs = Date.now();
            });
    }

    // Track context menu triggers so we know which item an actionSheet belongs to
    function captureItemContext(e) {
        if (!permissions || !permissions.EnableBrowseShareButtons) return;

        const target = e.target;
        if (!target || typeof target.closest !== 'function') return;

        const menuTrigger = target.closest('[data-action="menu"], .btnMoreCommands, .btnItemOptions');
        if (menuTrigger || e.type === 'contextmenu') {
            const extracted = extractItemFromElement(menuTrigger || target);
            if (extracted && extracted.Id && isShareableType(extracted.Type)) {
                lastMenuContext = { item: extracted, timestamp: Date.now() };
                return;
            }

            // On item detail page, the "..." button may not carry data-id directly
            const detailId = getDetailPageItemId();
            if (detailId) {
                const cached = itemMetadataCache.get(detailId);
                if (cached && isShareableType(cached.Type)) {
                    lastMenuContext = { item: cached, timestamp: Date.now() };
                } else {
                    fetchItemMetadata(detailId).then(function (meta) {
                        if (meta && isShareableType(meta.Type)) {
                            lastMenuContext = { item: meta, timestamp: Date.now() };
                            scheduleDomScan();
                        }
                    });
                }
            }
        }
    }

    document.addEventListener('click', captureItemContext, true);
    document.addEventListener('contextmenu', captureItemContext, true);
    window.addEventListener('hashchange', function () {
        refreshPermissions(false);
        scheduleDomScan();
    });
    document.addEventListener('visibilitychange', function () {
        if (!document.hidden) {
            refreshPermissions(false);
        }
    });

    const observer = new MutationObserver(function () {
        scheduleDomScan();
    });

    function start() {
        if (document.body) {
            observer.observe(document.body, { childList: true, subtree: true });
        }
        refreshPermissions(true);
        // Watch for late ApiClient login / account switch
        setInterval(function () {
            const key = getAuthKey();
            if (key !== currentAuthKey) {
                refreshPermissions(true);
            }
        }, 2000);
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }
})();
