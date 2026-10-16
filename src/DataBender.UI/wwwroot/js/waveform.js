// Rendu des formes d'onde, poignées de zone draggables et lecture audio.
// Aucune dépendance externe. Les enveloppes arrivent en float[] normalisés [-1, 1],
// la diff en fraction [0, 1].
window.dataBender = {
    _last: null,
    _dotnet: null,
    _dragging: null,      // 'start' | 'end' pendant un drag
    // Tout est en fractions du FICHIER (0..1). L'affichage passe par _toView,
    // qui projette dans la fenêtre visible.
    _region: { start: 0, end: 1 },
    _view: { start: 0, end: 1 },
    _overview: null,
    _panning: false,
    _zoomBusy: false,
    _zoomPending: 1,
    _zoomAnchor: 0,
    _panBusy: false,
    _panPending: 0,
    _recentreBusy: false,
    _recentrePending: null,
    _audio: {},           // { orig: {url, el}, dest: {url, el} }
    _rafId: null,
    _playPos: 0,          // tête de lecture partagée par les deux courbes, en fraction [0,1]
    _dragEndedAt: 0,
    _active: 'orig',      // piste que pilotent la barre d'espace et le clic droit
    _loop: null,          // { start, end } en fractions, quand la boucle est active

    // ---------- initialisation ----------

    init(dotnetRef) {
        this._dotnet = dotnetRef;
        if (this._hooked) return;
        this._hooked = true;

        // événements délégués : les éléments sont recréés à chaque rendu Blazor
        document.addEventListener('pointerdown', e => {
            const h = e.target.closest('[data-handle]');
            if (!h) return;
            e.preventDefault();
            // dmHandleStart est dessinée au min, dmHandleEnd au max : _region
            // doit être dans cet ordre AVANT de dire laquelle on tient, sinon
            // après un croisement la poignée saisie écrivait dans la borne
            // opposée, qui sautait d'un coup sous le curseur.
            this._sortRegion();
            this._dragging = h.dataset.handle;
            document.body.classList.add('dm-dragging');
        });

        window.addEventListener('pointermove', e => {
            if (!this._dragging) return;
            const pct = this._pctFromEvent(e);
            if (pct === null) return;
            this._region[this._dragging] = pct;
            this._applyRegion();
            this._notifyRegion(true);
        });

        window.addEventListener('pointerup', () => {
            if (!this._dragging) return;
            this._dragging = null;
            // et le serveur reçoit des bornes déjà triées
            this._sortRegion();
            this._dragEndedAt = performance.now();
            document.body.classList.remove('dm-dragging');
            this._notifyRegion(false);
        });

        // clic sur une courbe (hors barres de ciblage) = déplacer la tête de lecture
        document.addEventListener('click', e => {
            if (e.target.closest('[data-handle]')) return;
            // un relâchement de drag génère un click juste après : on l'ignore
            if (performance.now() - this._dragEndedAt < 250) return;
            const wrap = e.target.closest('.screen');
            if (!wrap) return;
            const v = this._fractionIn(e, wrap);
            if (v === null) return;
            this.seekFraction(this._toFile(v));
        });

        // molette sur un écran = zoom autour du curseur ; maj/horizontal = défilement
        document.addEventListener('wheel', e => {
            const screen = e.target.closest('.screen');
            if (!screen || !this._dotnet) return;
            e.preventDefault();
            const v = this._fractionIn(e, screen);
            if (v === null) return;

            if (e.shiftKey || Math.abs(e.deltaX) > Math.abs(e.deltaY)) {
                const amount = (e.shiftKey ? e.deltaY : e.deltaX) || e.deltaY;
                this._queuePan((amount / screen.clientWidth) * this._span());
                return;
            }
            const anchor = this._toFile(v);
            this._queueZoom(anchor, Math.pow(1.0016, -e.deltaY));
        }, { passive: false });

        // mini-carte : cliquer ou glisser déplace la fenêtre visible
        document.addEventListener('pointerdown', e => {
            const ov = e.target.closest('#dmOverview');
            if (!ov) return;
            e.preventDefault();
            this._panning = true;
            this._recentreFrom(e, ov);
        });
        window.addEventListener('pointermove', e => {
            if (!this._panning) return;
            const ov = document.getElementById('dmOverview');
            if (ov) this._recentreFrom(e, ov);
        });
        window.addEventListener('pointerup', () => { this._panning = false; });

        // clic droit sur la zone de visualisation = basculer entre original et détruit
        document.addEventListener('contextmenu', e => {
            if (!e.target.closest('.viz')) return;
            e.preventDefault();
            this.swap();
        });

        // barre d'espace = play/pause de la piste active
        document.addEventListener('keydown', e => {
            if (e.code !== 'Space' && e.key !== ' ') return;
            const t = e.target;
            // ne pas voler l'espace à une saisie de texte (champ seed, etc.)
            // ni à un entête de module, où il sert à replier/déplier
            if (t && (t.isContentEditable || t.tagName === 'TEXTAREA' || t.tagName === 'SELECT'
                      || t.closest('.mod-head'))) return;
            if (t && t.tagName === 'INPUT' && t.type !== 'range' && t.type !== 'checkbox') return;
            if (!Object.keys(this._audio).length && !this._dotnet) return;
            // empêche le scroll de page et l'activation du bouton qui a le focus
            e.preventDefault();
            this.toggle(this._active);
        });

        let t;
        window.addEventListener('resize', () => {
            clearTimeout(t);
            t = setTimeout(() => { if (this._last) this._draw(this._last); }, 80);
        });
    },

    // ---------- géométrie pointeur ----------

    /// Position horizontale du pointeur, en fraction [0,1] de la zone DESSINÉE
    /// d'un élément : sa padding-box, celle où s'inscrivent les canvas et les
    /// repères en position:absolute — pas sa border-box (getBoundingClientRect),
    /// qui compte en plus la bordure de --scrap-border-w. Même helper que
    /// dataGlitch.js. null si l'élément n'a pas de largeur.
    _fractionIn(e, el) {
        const w = el.clientWidth;
        if (w <= 0) return null;
        const left = el.getBoundingClientRect().left + el.clientLeft;
        return Math.min(1, Math.max(0, (e.clientX - left) / w));
    },

    _sortRegion() {
        const lo = Math.min(this._region.start, this._region.end);
        const hi = Math.max(this._region.start, this._region.end);
        this._region = { start: lo, end: hi };
    },

    // ---------- fenêtre visible ----------

    _span() { return Math.max(1e-9, this._view.end - this._view.start); },

    /// fraction fichier → position [0,1] dans la fenêtre affichée
    _toView(f) { return (f - this._view.start) / this._span(); },

    /// position [0,1] dans la fenêtre → fraction fichier
    _toFile(v) { return this._view.start + v * this._span(); },

    /// Le zoom demande un recalcul serveur : on n'en garde qu'un en vol et on
    /// cumule les crans de molette arrivés entre-temps, sinon la file s'allonge
    /// plus vite qu'elle ne se vide et le zoom continue après l'arrêt du geste.
    _queueZoom(anchor, factor) {
        this._zoomAnchor = anchor;
        this._zoomPending *= factor;
        if (this._zoomBusy) return;
        this._flushZoom();
    },

    async _flushZoom() {
        this._zoomBusy = true;
        while (Math.abs(this._zoomPending - 1) > 1e-4) {
            const f = this._zoomPending;
            this._zoomPending = 1;
            try { await this._dotnet.invokeMethodAsync('OnZoom', this._zoomAnchor, f); }
            catch (_) { break; }
        }
        this._zoomPending = 1;
        this._zoomBusy = false;
    },

    /// Même principe que _queueZoom pour le défilement et la mini-carte : un
    /// seul appel en vol, les crans/positions arrivés entre-temps sont cumulés
    /// (défilement) ou remplacés par le dernier (mini-carte). Sans ça, chaque
    /// événement d'un geste de trackpad empilait un recalcul serveur.
    _queuePan(delta) {
        this._panPending += delta;
        if (this._panBusy) return;
        this._flushPan();
    },

    async _flushPan() {
        this._panBusy = true;
        while (this._panPending !== 0) {
            const d = this._panPending;
            this._panPending = 0;
            try { await this._dotnet.invokeMethodAsync('OnPan', d); }
            catch (_) { break; }
        }
        this._panPending = 0;
        this._panBusy = false;
    },

    _queueRecentre(f) {
        this._recentrePending = f;
        if (this._recentreBusy) return;
        this._flushRecentre();
    },

    async _flushRecentre() {
        this._recentreBusy = true;
        while (this._recentrePending !== null) {
            const f = this._recentrePending;
            this._recentrePending = null;
            try { await this._dotnet.invokeMethodAsync('OnRecentre', f); }
            catch (_) { break; }
        }
        this._recentrePending = null;
        this._recentreBusy = false;
    },

    _recentreFrom(e, ov) {
        if (!this._dotnet) return;
        const f = this._fractionIn(e, ov);
        if (f !== null) this._queueRecentre(f);
    },

    _pctFromEvent(e) {
        const overlay = document.getElementById('dmOverlay');
        if (!overlay) return null;
        const v = this._fractionIn(e, overlay);
        if (v === null) return null;
        return Math.min(1, Math.max(0, this._toFile(v)));
    },

    _notifyRegion(throttled) {
        // _last est rejoué tel quel au changement de thème : sans cette mise à
        // jour, il remettait les poignées là où le serveur les avait vues en
        // dernier, alors que le serveur, lui, garde la zone glissée
        if (this._last) this._last.region = { start: this._region.start, end: this._region.end };
        if (!this._dotnet) return;
        const send = () => this._dotnet.invokeMethodAsync('OnRegionChanged', this._region.start, this._region.end);
        if (!throttled) { send(); return; }
        const now = performance.now();
        if (!this._lastNotify || now - this._lastNotify > 90) {
            this._lastNotify = now;
            send();
        }
    },

    // ---------- rendu ----------

    render(payload) {
        this._last = payload;
        if (payload.view) this._view = { start: payload.view.start, end: payload.view.end };
        if (payload.region && !this._dragging) {
            this._region = { start: payload.region.start, end: payload.region.end };
        }
        // la silhouette n'est renvoyée qu'au changement de fichier
        if (payload.overview) this._overview = payload.overview;
        this._draw(payload);
        this._applyRegion();
        this._renderPlayheads();
        this._drawOverview();
    },

    _draw(p) {
        // trace neutre pour l'intact, trace cuivre pour l'abîmé — jamais l'inverse
        if (p.origMin) this._drawWave('origCanvas', p.origMin, p.origMax, '--scrap-trace');
        if (p.destMin) this._drawWave('destCanvas', p.destMin, p.destMax, '--scrap-trace-hot');
        if (p.diff) this._drawDiff('diffCanvas', p.diff);
        if (p.spectro) this._drawSpectro('spectroCanvas', p.spectro);
        this._applyBand(p.band);
        this._applyLoopMarkers(p.loop);
    },

    /// Spectrogramme : cellules 0-255 envoyées en base64, colonnes × lignes,
    /// ligne 0 = grave. On dessine dans un ImageData à la taille des données puis
    /// on laisse le canvas étirer — bien plus rapide que des milliers de fillRect.
    _drawSpectro(id, spectro) {
        const p = this._prep(id);
        if (!p) return;
        const { ctx, w, h } = p;
        const cells = this._bytes(spectro.cells);
        const cols = spectro.columns, rows = spectro.rows;
        if (!cols || !rows || cells.length < cols * rows) return;

        // Rampe 3 arrêts (plancher → cuivre → crête), construite UNE FOIS par
        // dessin plutôt qu'un getComputedStyle par pixel : cells ne contient
        // que 256 valeurs possibles (un byte), donc une LUT de 256 entrées
        // couvre l'intégralité du domaine. Elle s'inverse en thème clair
        // (plancher = papier, crête = encre) — d'où trois tokens plutôt
        // qu'une rampe par canal codée en dur.
        const s0 = scrapTheme.rgb('--scrap-spectro-0');
        const s1 = scrapTheme.rgb('--scrap-spectro-1');
        const s2 = scrapTheme.rgb('--scrap-spectro-2');
        const lut = new Uint8Array(256 * 3);
        for (let i = 0; i < 256; i++) {
            // Exposants conservés de la rampe ambre d'origine : sans eux le
            // plancher de bruit remonte et le spectrogramme devient un aplat
            // sans structure lisible.
            const t = Math.pow(i / 255, 1.6);
            const seg = t < 0.5 ? 0 : 1;
            const u = seg === 0 ? Math.pow(t * 2, 1.4) : (t - 0.5) * 2;
            const a = seg === 0 ? s0 : s1, b = seg === 0 ? s1 : s2;
            lut[i * 3] = a[0] + (b[0] - a[0]) * u;
            lut[i * 3 + 1] = a[1] + (b[1] - a[1]) * u;
            lut[i * 3 + 2] = a[2] + (b[2] - a[2]) * u;
        }

        const img = ctx.createImageData(cols, rows);
        for (let c = 0; c < cols; c++) {
            for (let r = 0; r < rows; r++) {
                const v = cells[c * rows + r];
                // ligne 0 = grave => dessinée en bas
                const px = ((rows - 1 - r) * cols + c) * 4;
                img.data[px] = lut[v * 3];
                img.data[px + 1] = lut[v * 3 + 1];
                img.data[px + 2] = lut[v * 3 + 2];
                img.data[px + 3] = 255;
            }
        }

        const off = document.createElement('canvas');
        off.width = cols; off.height = rows;
        off.getContext('2d').putImageData(img, 0, 0);
        ctx.imageSmoothingEnabled = true;
        ctx.drawImage(off, 0, 0, w, h);
    },

    /// Blazor livre les byte[] en Uint8Array natif ; on garde le décodage base64
    /// en repli au cas où l'interop bascule sur du JSON.
    _bytes(v) {
        if (ArrayBuffer.isView(v)) return v;
        if (Array.isArray(v)) return Uint8Array.from(v);
        const bin = atob(v);
        const out = new Uint8Array(bin.length);
        for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
        return out;
    },

    /// Mise à jour seule des repères de bande. Repasser par render() renverrait tout
    /// le spectrogramme à chaque cran de curseur, pour rien.
    setBand(band) { this._applyBand(band); if (this._last) this._last.band = band; },

    /// Mini-carte : silhouette du fichier entier, zone ciblée, fenêtre visible et
    /// tête de lecture — le seul repère qui reste quand on est zoomé très près.
    _drawOverview() {
        const p = this._prep('overviewCanvas');
        if (p && this._overview) {
            const { ctx, w, h } = p;
            const { min, max } = this._overview;
            const n = min.length, mid = h / 2;
            ctx.fillStyle = scrapTheme.rgba('--scrap-trace', 0.85);
            ctx.beginPath();
            ctx.moveTo(0, mid);
            for (let i = 0; i < n; i++) ctx.lineTo((i / n) * w, mid - max[i] * mid);
            for (let i = n - 1; i >= 0; i--) ctx.lineTo((i / n) * w, mid - min[i] * mid);
            ctx.closePath();
            ctx.fill();
        }

        const lo = Math.min(this._region.start, this._region.end);
        const hi = Math.max(this._region.start, this._region.end);
        const set = (id, l, wd) => {
            const el = document.getElementById(id);
            if (!el) return;
            el.style.left = (l * 100) + '%';
            if (wd !== undefined) el.style.width = (wd * 100) + '%';
        };
        set('dmOvRegion', lo, Math.max(0, hi - lo));
        set('dmOvWindow', this._view.start, this._span());
        set('dmOvHead', this._playPos);
    },

    /// Barres horizontales : position verticale = 0 en bas (grave), 1 en haut (aigu).
    _applyBand(band) {
        const lowEl = document.getElementById('dmBandLow');
        const highEl = document.getElementById('dmBandHigh');
        const fill = document.getElementById('dmBandFill');
        if (!lowEl || !highEl || !fill || !band) return;
        const lo = Math.min(band.low, band.high), hi = Math.max(band.low, band.high);
        lowEl.style.bottom = (lo * 100) + '%';
        highEl.style.bottom = (hi * 100) + '%';
        fill.style.bottom = (lo * 100) + '%';
        fill.style.height = ((hi - lo) * 100) + '%';
    },

    _applyLoopMarkers(loop) {
        this._loop = loop || null;
        const el = document.getElementById('dmLoopZone');
        if (!el) return;
        if (!loop) { el.style.display = 'none'; return; }
        const a = Math.min(1, Math.max(0, this._toView(loop.start)));
        const b = Math.min(1, Math.max(0, this._toView(loop.end)));
        // entièrement hors de la fenêtre : rien à montrer
        if (b <= 0 || a >= 1 || b - a <= 0) { el.style.display = 'none'; return; }
        el.style.display = 'block';
        el.style.left = (a * 100) + '%';
        el.style.width = ((b - a) * 100) + '%';
    },

    _applyRegion() {
        const lo = this._toView(Math.min(this._region.start, this._region.end));
        const hi = this._toView(Math.max(this._region.start, this._region.end));

        // une poignée hors de la fenêtre n'est pas saisissable : on la cache plutôt
        // que de la coller au bord, où elle mentirait sur la position réelle
        const handle = (id, v) => {
            const el = document.getElementById(id);
            if (!el) return;
            const out = v < -0.001 || v > 1.001;
            el.style.display = out ? 'none' : 'block';
            if (!out) el.style.left = (v * 100) + '%';
        };
        handle('dmHandleStart', lo);
        handle('dmHandleEnd', hi);

        const clamp = v => Math.min(1, Math.max(0, v));
        const set = (id, prop, val) => { const el = document.getElementById(id); if (el) el.style[prop] = val; };
        set('dmShadeL', 'width', (clamp(lo) * 100) + '%');
        set('dmShadeR', 'left', (clamp(hi) * 100) + '%');
        set('dmShadeR', 'width', ((1 - clamp(hi)) * 100) + '%');
    },

    _prep(id) {
        const canvas = document.getElementById(id);
        if (!canvas) return null;
        const dpr = window.devicePixelRatio || 1;
        const rect = canvas.getBoundingClientRect();
        const w = Math.max(1, Math.floor(rect.width));
        const h = Math.max(1, Math.floor(rect.height));
        canvas.width = w * dpr;
        canvas.height = h * dpr;
        const ctx = canvas.getContext('2d');
        ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        ctx.clearRect(0, 0, w, h);
        return { ctx, w, h };
    },

    // token : nom de custom property ('--scrap-trace' / '--scrap-trace-hot'),
    // pas un triplet "r,g,b" — voir les deux appels dans _draw ci-dessus.
    _drawWave(id, min, max, token) {
        const p = this._prep(id);
        if (!p) return;
        const { ctx, w, h } = p;
        const mid = h / 2;

        ctx.strokeStyle = scrapTheme.color('--scrap-screen-line');
        ctx.lineWidth = 1;
        ctx.beginPath(); ctx.moveTo(0, mid); ctx.lineTo(w, mid); ctx.stroke();

        const n = min.length;
        ctx.fillStyle = scrapTheme.rgba(token, 0.92);
        ctx.beginPath();
        ctx.moveTo(0, mid);
        for (let i = 0; i < n; i++) ctx.lineTo((i / n) * w, mid - max[i] * mid);
        for (let i = n - 1; i >= 0; i--) ctx.lineTo((i / n) * w, mid - min[i] * mid);
        ctx.closePath();
        ctx.fill();
    },

    _drawDiff(id, diff) {
        const p = this._prep(id);
        if (!p) return;
        const { ctx, w, h } = p;
        const n = diff.length;
        const bw = Math.max(1, w / n + 0.6);
        // Cuivre sourd quand c'est léger, cuivre franc quand c'est massif. Les
        // deux bornes sont des tokens et non une rampe codée en dur : le sens
        // de la rampe s'inverse selon le thème (sur papier, "plus de dégâts"
        // veut dire plus SOMBRE ; sur la plaque noire, plus CLAIR). Hissées
        // hors de la boucle : un getComputedStyle par colonne serait ruineux.
        const lo = scrapTheme.rgb('--scrap-diff-lo');
        const hi = scrapTheme.rgb('--scrap-diff-hi');
        for (let i = 0; i < n; i++) {
            const d = Math.min(1, Math.max(0, diff[i]));
            if (d <= 0) continue;
            const x = (i / n) * w;
            const bh = Math.max(2, d * h);
            const r = Math.round(lo[0] + (hi[0] - lo[0]) * d);
            const g = Math.round(lo[1] + (hi[1] - lo[1]) * d);
            const b = Math.round(lo[2] + (hi[2] - lo[2]) * d);
            ctx.fillStyle = `rgba(${r},${g},${b},${0.42 + 0.58 * d})`;
            ctx.fillRect(x, h - bh, bw, bh);
        }
    },

    // ---------- lecture audio ----------

    async setAudio(kind, streamRef) {
        const buf = await streamRef.arrayBuffer();
        this._disposeAudio(kind);
        const url = URL.createObjectURL(new Blob([buf], { type: 'audio/wav' }));
        const el = new Audio(url);
        el.addEventListener('ended', () => {
            // Boucle qui va jusqu'au bout du fichier (le cas par défaut : zone =
            // tout le fichier) : le navigateur se met en pause à la fin avant que
            // rAF ou timeupdate n'aient vu la position franchir loop.end. On
            // relance donc depuis le début de boucle au lieu de tout arrêter.
            if (this._loop && this._audio[kind]?.el === el) {
                this._playPos = this._loop.start;
                this._applyPosToElements();
                this._renderPlayheads();
                el.play().then(() => this._startRaf(), () => this._report(kind, false, 'illisible'));
                return;
            }
            this._playPos = 0;
            this._applyPosToElements();
            this._renderPlayheads();
            this._report(kind, false);
        });
        el.addEventListener('error', () => {
            // sans ce pause() l'élément reste "non-pausé" alors qu'il ne joue pas :
            // le clic suivant serait interprété comme une pause au lieu d'un nouvel essai
            el.pause();
            this._report(kind, false, 'illisible');
        });
        // la nouvelle piste rejoint la tête de lecture partagée
        el.addEventListener('loadedmetadata', () => this._applyPosToElements());
        // filet pour la boucle : requestAnimationFrame est suspendu quand l'onglet
        // passe en arrière-plan, alors que timeupdate continue d'arriver
        el.addEventListener('timeupdate', () => { if (!el.paused) this._checkLoop(el); });
        this._audio[kind] = { url, el };
        this._applyPosToElements();
        this._renderPlayheads();
        return true;
    },

    hasAudio(kind) { return !!this._audio[kind]; },

    /// Déplace la tête de lecture partagée (les deux courbes restent alignées).
    seekFraction(frac) {
        this._playPos = Math.min(1, Math.max(0, frac));
        this._applyPosToElements();
        this._renderPlayheads();
        return this._playPos;
    },

    playPosition() { return this._playPos; },

    _applyPosToElements() {
        for (const k of Object.keys(this._audio)) {
            const el = this._audio[k]?.el;
            if (el && el.duration > 0 && isFinite(el.duration)) {
                try { el.currentTime = this._playPos * el.duration; } catch (_) { /* pas encore prêt */ }
            }
        }
    },

    _renderPlayheads() {
        for (const k of ['orig', 'dest', 'spectro']) this._setPlayhead(k, this._playPos);
        const head = document.getElementById('dmOvHead');
        if (head) head.style.left = (this._playPos * 100) + '%';
    },

    _isPlaying(kind) {
        const a = this._audio[kind];
        return !!a && !a.el.paused && !a.el.error;
    },

    /// La piste détruite n'est transférée qu'à la demande : on la réclame au serveur.
    async _ensureAudio(kind) {
        if (this._audio[kind]) return true;
        if (kind === 'dest' && this._dotnet) {
            await this._dotnet.invokeMethodAsync('EnsureDestAudio');
        }
        return !!this._audio[kind];
    },

    setActive(kind) {
        if (this._active === kind) return;
        this._active = kind;
        if (this._dotnet) this._dotnet.invokeMethodAsync('OnActiveChanged', kind);
    },

    /// Définit (ou retire avec null) la boucle sur la zone détruite.
    setLoop(loop) {
        // idem pour la boucle : un redimensionnement rejoue _last.loop, qui
        // coupait (ou relançait) la boucle sans que la case ait bougé
        if (this._last) this._last.loop = loop || null;
        this._applyLoopMarkers(loop);
        if (loop) this.seekFraction(loop.start);
    },

    async play(kind) {
        const a = this._audio[kind];
        if (!a) return false;
        if (a.el.error) { this._report(kind, false, 'illisible'); return false; }
        // une seule lecture à la fois : comparer, pas superposer
        for (const k of Object.keys(this._audio)) if (k !== kind) this.pause(k);
        // lancer hors de la boucle ne servirait à rien : on rentre dedans
        if (this._loop && (this._playPos < this._loop.start || this._playPos >= this._loop.end))
            this._playPos = this._loop.start;
        this._applyPosToElements(); // reprendre là où la tête de lecture a été posée
        try {
            await a.el.play();
        } catch (err) {
            this._report(kind, false, 'illisible');
            return false;
        }
        this._report(kind, true);
        this._startRaf();
        return true;
    },

    async toggle(kind) {
        if (!await this._ensureAudio(kind)) return false;
        this.setActive(kind);
        if (this._isPlaying(kind)) { this.pause(kind); return false; }
        return await this.play(kind);
    },

    /// Bascule original ↔ détruit en gardant la position : l'A/B se fait à l'oreille,
    /// au même endroit du signal, et la lecture continue si elle était en cours.
    async swap() {
        const from = this._active;
        const to = from === 'orig' ? 'dest' : 'orig';
        const wasPlaying = this._isPlaying(from);
        this.pause(from);
        if (!await this._ensureAudio(to)) return false;
        this.setActive(to);
        this._applyPosToElements();
        if (wasPlaying) await this.play(to);
        return true;
    },

    activeTrack() { return this._active; },

    /// Met en pause sans bouger la tête de lecture.
    pause(kind) {
        const a = this._audio[kind];
        if (!a || a.el.paused) return;
        a.el.pause();
        this._report(kind, false);
    },

    /// La piste ne correspond plus au buffer : on la jette, elle sera redemandée au besoin.
    invalidate(kind) {
        this.pause(kind);
        this._disposeAudio(kind);
    },

    /// Nouveau fichier : tout repart de zéro.
    reset() {
        for (const k of Object.keys(this._audio)) {
            this._report(k, false);
            this._disposeAudio(k);
        }
        this._playPos = 0;
        this._renderPlayheads();
        this._applyLoopMarkers(null);
        this.setActive('orig');
    },

    _disposeAudio(kind) {
        const a = this._audio[kind];
        if (!a) return;
        a.el.pause();
        URL.revokeObjectURL(a.url);
        delete this._audio[kind];
    },

    _report(kind, playing, problem) {
        if (this._dotnet) this._dotnet.invokeMethodAsync('OnPlaybackChanged', kind, playing, problem || '');
    },

    /// Ramène la lecture au début de boucle dès que la fin est franchie.
    _checkLoop(el) {
        if (!this._loop || !el.duration) return;
        const pos = el.currentTime / el.duration;
        if (pos < this._loop.end) return;
        this._playPos = this._loop.start;
        el.currentTime = this._loop.start * el.duration;
        this._renderPlayheads();
    },

    _startRaf() {
        if (this._rafId) return;
        const tick = () => {
            let playing = null;
            for (const k of Object.keys(this._audio)) {
                const a = this._audio[k];
                if (a && !a.el.paused && a.el.duration > 0) { playing = a.el; break; }
            }
            if (playing) {
                // la piste en cours pilote la position ; les deux têtes la suivent
                this._playPos = playing.currentTime / playing.duration;
                this._checkLoop(playing);
                this._renderPlayheads();
                this._rafId = requestAnimationFrame(tick);
            } else {
                this._rafId = null;
            }
        };
        this._rafId = requestAnimationFrame(tick);
    },

    _setPlayhead(kind, frac) {
        const el = document.getElementById(kind + 'Playhead');
        if (!el) return;
        const v = this._toView(frac);
        // zoomé, la lecture sort vite du cadre : mieux vaut pas de trait qu'un
        // trait bloqué sur le bord, qui laisserait croire que le son est là
        if (v < 0 || v > 1) { el.style.display = 'none'; return; }
        el.style.display = 'block';
        el.style.left = (v * 100) + '%';
    },

    // ---------- export ----------

    async download(name, streamRef) {
        const buffer = await streamRef.arrayBuffer();
        const url = URL.createObjectURL(new Blob([buffer]));
        const a = document.createElement('a');
        a.href = url;
        a.download = name;
        document.body.appendChild(a);
        a.click();
        a.remove();
        URL.revokeObjectURL(url);
    }
};

// Le CSS bascule en silence (basculement système, ou bouton .theme-toggle) :
// sans cet abonnement, waveform/spectrogramme/diff garderaient l'ancienne
// palette jusqu'au prochain redimensionnement. window.dataBender est un
// objet distinct de window.dataGlitch (pas de squelette partagé chargé ici,
// voir le commentaire de tête de fichier) : il lui faut son propre abonnement.
scrapTheme.onChange(() => {
    if (window.dataBender._last && typeof window.dataBender.render === 'function') {
        window.dataBender.render(window.dataBender._last);
    }
});
