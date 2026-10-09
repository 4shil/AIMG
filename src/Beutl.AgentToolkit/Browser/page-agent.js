// The page side of the browser tools. BrowserPageScript wraps this function expression in a call:
// (function)(operation, arguments, code, host). It runs in the page's own world, so everything it reads is
// what the page chose to show, and it must answer synchronously with one JSON string.
(function (op, args, code, host) {
    'use strict';

    var KEY = '__beutlAgent';
    var HOOKED = '__beutlAgentHooked';
    var state = window[KEY];
    if (!state || state.v !== 1) {
        // Refs carry three letters of their own document, so a ref from a page the tab has left names nothing in
        // the next one instead of whatever got the same number there.
        var letters = '';
        for (var i = 0; i < 3; i++) letters += String.fromCharCode(97 + Math.floor(Math.random() * 26));
        state = { v: 1, next: 1, token: letters, byId: new Map(), ids: new WeakMap(), pending: {}, nextPending: 1 };
        try {
            Object.defineProperty(window, KEY, { value: state, configurable: true, enumerable: false, writable: true });
        } catch (e) {
            window[KEY] = state;
        }
    }

    // The host can know a frame by another number once its page has come back from the history. Refs given out now name
    // the new one.
    if (args && args.frameId && state.frameId !== args.frameId) {
        state.frameId = args.frameId;
        state.ids = new WeakMap();
    }

    // How long after an agent's action a dialog the page opens counts as an answer to that action.
    var DIALOG_WINDOW = 5000;
    // The longest piece of a line a page of the outline is made of. It is no longer than the smallest maxChars, so
    // a piece always fits, and it does not depend on maxChars, so a cursor means the same in every call.
    var PIECE_LIMIT = 1000;
    var MAX_NODES = 60000;
    var NAME_LIMIT = 120;
    var TEXT_LIMIT = 400;
    var ATTRIBUTE_LIMIT = 200;

    var SKIPPED = { SCRIPT: 1, STYLE: 1, NOSCRIPT: 1, TEMPLATE: 1, HEAD: 1, META: 1, LINK: 1, TITLE: 1, BASE: 1, PARAM: 1, SOURCE: 1, TRACK: 1 };
    var INTERACTIVE_ROLES = {
        button: 1, link: 1, checkbox: 1, radio: 1, tab: 1, menuitem: 1, menuitemcheckbox: 1, menuitemradio: 1,
        option: 1, 'switch': 1, textbox: 1, searchbox: 1, combobox: 1, listbox: 1, slider: 1, spinbutton: 1, treeitem: 1
    };
    var LANDMARK_ROLES = {
        navigation: 1, main: 1, banner: 1, contentinfo: 1, complementary: 1, form: 1, search: 1, dialog: 1,
        alertdialog: 1, alert: 1, region: 1, article: 1, menu: 1, tablist: 1, toolbar: 1
    };
    // Roles named by what they contain.
    var CONTENT_NAMED = {
        button: 1, link: 1, heading: 1, option: 1, tab: 1, menuitem: 1, menuitemcheckbox: 1, menuitemradio: 1,
        checkbox: 1, radio: 1, 'switch': 1, treeitem: 1, clickable: 1
    };
    var INTERACTIVE_SELECTOR = 'a[href],button,input:not([type=hidden]),select,textarea,summary,[onclick],'
        + '[contenteditable=""],[contenteditable=true],[tabindex]:not([tabindex="-1"]),[role=button],[role=link],'
        + '[role=checkbox],[role=radio],[role=tab],[role=menuitem],[role=option],[role=switch],[role=textbox],[role=combobox]';
    var TEXT_INPUTS = { text: 1, search: 1, email: 1, url: 1, tel: 1, password: 1, number: 1 };
    var BUTTON_INPUTS = { button: 1, submit: 1, reset: 1, image: 1 };

    // A page's alert, confirm and prompt would stop the page, and in some engines the whole tab, until somebody
    // answers. One opened right after an agent's action is the agent's to answer: it is recorded and answered at
    // once, as cancelled unless handleDialog said otherwise. Any other still reaches the user, and so does one
    // that follows the user's own click or key press, which script events never look like.
    function installDialogs() {
        if (!state.dialogs) {
            state.dialogs = [];
            state.nextAnswer = null;
            state.answer = null;
            state.lastAction = 0;
            state.lastUserInput = 0;
        }
        hookWindow(window);
    }

    // A frame has its own alert, confirm and prompt, and its input events never reach the page around it, so each
    // frame the tools can reach is hooked too. The mark is on the window itself: a frame that loads another page
    // gets a new window, which is hooked again.
    function hookWindow(view) {
        if (!Object.prototype.hasOwnProperty.call(view, HOOKED)) {
            Object.defineProperty(view, HOOKED, { value: true });
            hookInput(view);
            ['alert', 'confirm', 'prompt'].forEach(function (name) { hookDialog(view, name); });
        }
        var frames = view.document.querySelectorAll('iframe,frame');
        for (var i = 0; i < frames.length; i++) {
            try {
                if (frames[i].contentDocument) hookWindow(frames[i].contentWindow);
            } catch (e) { /* a frame of another site, which the tools do not reach */ }
        }
    }

    function hookInput(view) {
        // The end of a press counts as well: a click the user began before an agent's action runs its handler after it.
        ['pointerdown', 'pointerup', 'mousedown', 'mouseup', 'click', 'keydown', 'keyup', 'touchstart', 'touchend'].forEach(function (type) {
            view.addEventListener(type, function (event) {
                if (!event.isTrusted) return;
                state.lastUserInput = Date.now();
                // The user has taken over; an answer the agent chose is for neither what they do nor what comes after.
                state.answer = null;
                state.nextAnswer = null;
            }, true);
        });
    }

    function hookDialog(view, name) {
        var original = view[name];
        if (typeof original !== 'function') return;
        view[name] = function (message, value) {
            if (Date.now() - state.lastAction > DIALOG_WINDOW || state.lastUserInput >= state.lastAction)
                return original.apply(view, arguments);
            var text = String(message === undefined ? '' : message);
            // The answer the agent chose is for the dialog it named, once.
            var answer = state.answer;
            if (answer && answer.message && text.indexOf(answer.message) < 0) answer = null;
            else state.answer = null;
            var accepted = name === 'alert' || !!(answer && answer.accept);
            if (state.dialogs.length < 20) state.dialogs.push({ type: name, message: clip(text, 500), accepted: accepted });
            if (name === 'alert') return undefined;
            if (name === 'confirm') return accepted;
            if (!accepted) return null;
            return answer.text != null ? String(answer.text) : (value == null ? '' : String(value));
        };
    }

    // Starts an agent's action. The answer handleDialog chose belongs to this action alone: an action that
    // opens no dialog uses it up, so it cannot say OK to a dialog of some later action. sameAction continues
    // the action of the call before, as the Enter after typing does.
    function agentActs(sameAction) {
        installDialogs();
        state.lastAction = Date.now();
        if (!sameAction) {
            state.answer = state.nextAnswer;
            state.nextAnswer = null;
        }
    }

    // Adds the dialogs answered since the last result that reported them.
    function takeDialogs(result) {
        if (state.dialogs && state.dialogs.length) {
            result.dialogs = state.dialogs;
            state.dialogs = [];
        }
        return result;
    }

    function handleDialog(a) {
        installDialogs();
        state.nextAnswer = { accept: !!a.accept, text: a.promptText, message: a.message ? String(a.message) : null };
        return takeDialogs({ page: pageInfo() });
    }

    function forgetAnswer() {
        state.answer = null;
        state.nextAnswer = null;
        return {};
    }

    var CONSOLE_LEVELS = { error: 0, warn: 1, info: 2, log: 2, debug: 3 };
    var CONSOLE_LIMIT = 200;
    var CONSOLE_TEXT_LIMIT = 1000;

    function ownValue(value, key) {
        var property = Object.getOwnPropertyDescriptor(value, key);
        return property && 'value' in property ? property.value : undefined;
    }

    // What a value looks like in the console, in short. The getters of an object stay unread, since to write it to the
    // console must not change the page.
    function preview(value, depth) {
        if (typeof value === 'string') return depth ? JSON.stringify(clip(value, ATTRIBUTE_LIMIT)) : value;
        if (typeof value === 'function') return 'function ' + String(ownValue(value, 'name') || '');
        if (value === null || typeof value !== 'object') return String(value);
        if (value instanceof Error) {
            // In some engines the stack begins with what the error says, in others without it.
            var said = String(value);
            return !value.stack ? said : value.stack.indexOf(said) >= 0 ? value.stack : said + '\n' + value.stack;
        }
        if (value instanceof Element) {
            // A form's fields can stand in for its own properties.
            var id = Element.prototype.getAttribute.call(value, 'id');
            return '<' + Object.getOwnPropertyDescriptor(Element.prototype, 'localName').get.call(value) + (id ? ' id=' + JSON.stringify(id) : '') + '>';
        }
        var list = Array.isArray(value);
        if (depth > 1) return list ? '[…]' : '{…}';
        var keys = Object.keys(value);
        var parts = keys.slice(0, 10).map(function (key) {
            var property = Object.getOwnPropertyDescriptor(value, key);
            return (list ? '' : key + ': ') + (property && 'value' in property ? preview(property.value, depth + 1) : '…');
        });
        if (keys.length > 10) parts.push('…');
        return (list ? '[' : '{') + parts.join(', ') + (list ? ']' : '}');
    }

    function consoleText(values) {
        values = Array.prototype.slice.call(values);
        if (typeof values[0] === 'string' && values[0].indexOf('%') >= 0) {
            var format = values.shift();
            values.unshift(format.replace(/%([sdifoOc%])/g, function (match, kind) {
                if (kind === '%') return '%';
                if (!values.length) return match;
                var value = values.shift();
                return kind === 'c' ? '' : preview(value, 0);
            }));
        }
        return clip(values.map(function (value) { return preview(value, 0); }).join(' '), CONSOLE_TEXT_LIMIT);
    }

    // Records what the page writes to its console from now on. It is not done to every page the user opens: a site can
    // take a changed console for a sign of a robot. What goes wrong before is in __beutlErrors, which changes nothing.
    function hookConsole() {
        if (state.console) return;
        state.console = [];
        Object.keys(CONSOLE_LEVELS).forEach(function (name) {
            var original = console[name];
            if (typeof original !== 'function') return;
            function write() {
                try {
                    state.console.push({ level: name === 'warn' ? 'warning' : name === 'log' ? 'info' : name, rank: CONSOLE_LEVELS[name], text: consoleText(arguments), source: null, time: Date.now() });
                    if (state.console.length > CONSOLE_LIMIT) state.console.shift();
                } catch (e) { /* what cannot be shown is left out */ }
                return original.apply(this, arguments);
            }
            // A page can have closed its console to changes. What it writes is then not recorded.
            try { console[name] = write; } catch (e) { /* see above */ }
        });
    }

    // A script of the agent's that is no expression fails to parse as one first, which some engines count as an error of the
    // page. The agent's part of the script comes after this library, so the error is on a line past its end.
    function forgetParseErrors(libraryLines) {
        var errors = window.__beutlErrors || [];
        for (var i = errors.length - 1; i >= 0; i--) {
            var line = /:(\d+)$/.exec(errors[i].source || '');
            if (line && Number(line[1]) >= libraryLines && /SyntaxError/.test(errors[i].text) && Date.now() - errors[i].time < 2000) errors.splice(i, 1);
        }
    }

    function consoleMessages(a) {
        var now = Date.now();
        var query = a.query ? String(a.query).toLowerCase() : '';
        var errors = (window.__beutlErrors || []).map(function (error) {
            return { level: 'error', rank: 0, text: String(error.text), source: error.source || null, time: error.time };
        });
        var found = errors.concat(state.console).filter(function (item) {
            return item.rank <= a.rank && (!query || item.text.toLowerCase().indexOf(query) >= 0);
        });
        found.reverse().sort(function (x, y) { return y.time - x.time; });
        var shown = [];
        var length = 0;
        for (var i = 0; i < found.length && shown.length < (a.limit | 0); i++) {
            length += found[i].text.length;
            if (shown.length && length > (a.maxChars | 0)) break;
            shown.push({
                level: found[i].level, text: found[i].text, source: found[i].source,
                secondsAgo: Math.max(0, Math.round((now - found[i].time) / 100) / 10)
            });
        }
        return { page: pageInfo(), messages: shown, total: found.length };
    }

    function waitProbe(a) {
        var result = { page: pageInfo(), matched: null };
        var shown = collapse(document.body ? document.body.innerText : '').toLowerCase();
        if (a.text && shown.indexOf(collapse(a.text).toLowerCase()) >= 0) {
            result.matched = 'text';
        } else if (a.textGone && shown.indexOf(collapse(a.textGone).toLowerCase()) < 0) {
            result.matched = 'textGone';
        } else if (a.selector) {
            var found;
            try {
                found = document.querySelector(a.selector);
            } catch (e) {
                throw fail('invalid_selector', 'The selector is not valid CSS: ' + e.message);
            }
            if (found) {
                result.matched = 'selector';
                result.element = describe(found).line;
            }
        }
        return result;
    }

    function fail(code, message) {
        var error = new Error(message);
        error.beutlCode = code;
        return error;
    }

    function collapse(text) {
        return String(text == null ? '' : text).replace(/\s+/g, ' ').trim();
    }

    // Half a character, which a page can hold and a cut can leave, is escaped by JSON.stringify and refused by the host.
    function answerText(result) {
        // An escaped backslash is matched first, so text that spells such an escape out stays as it is.
        return JSON.stringify(result).replace(/\\(\\|ud[89a-f][0-9a-f]{2})/gi, function (match, escaped) {
            return escaped === '\\' ? match : '\\ufffd';
        });
    }

    function clip(text, limit) {
        return text.length > limit ? text.slice(0, limit) + '…' : text;
    }

    function quote(text, limit) {
        return JSON.stringify(clip(collapse(text), limit));
    }

    function viewOf(el) {
        return el.ownerDocument.defaultView || window;
    }

    function styleOf(el) {
        return viewOf(el).getComputedStyle(el);
    }

    function refOf(el) {
        var id = state.ids.get(el);
        if (!id) {
            // A frame of another site runs this script by itself. The host finds it again by the number it gave the frame.
            id = (args.frameId ? 'f' + args.frameId : '') + 'e' + state.next++ + state.token;
            state.ids.set(el, id);
            state.byId.set(id, typeof WeakRef === 'function' ? new WeakRef(el) : { deref: function () { return el; } });
        }
        return id;
    }

    function resolve(ref) {
        var holder = state.byId.get(ref);
        var el = holder && holder.deref();
        if (!el || !el.isConnected) {
            if (holder) state.byId.delete(ref);
            throw fail('stale_ref', 'Element ' + ref + ' is no longer on the page.');
        }
        return el;
    }

    function inputType(el) {
        return (el.getAttribute('type') || 'text').toLowerCase();
    }

    function isOtherSiteFrame(el) {
        if (el.tagName !== 'IFRAME' && el.tagName !== 'FRAME') return false;
        try {
            return !el.contentDocument && !!el.contentWindow;
        } catch (e) {
            return true;
        }
    }

    // Which frame of the tab a window is: its place in each window around it, from the outside in. A window can be
    // counted and compared from any site.
    function framePath(view) {
        var path = [];
        for (; view !== view.top; view = view.parent) {
            var index = 0;
            while (index < view.parent.length && view.parent[index] !== view) index++;
            path.unshift(index);
        }
        return path;
    }

    // The operations that go on inside a frame of another site when they are for the frame itself, or a point in it.
    var FRAME_OPERATIONS = { readPage: 1, find: 1, requests: 1, click: 1, hover: 1, type: 1, pressKey: 1, scroll: 1, downloadTarget: 1, fill: 1 };

    // Where an operation goes on, when that is a frame this script does not reach into. The host runs it there.
    function redirect(op, a) {
        if (!FRAME_OPERATIONS[op]) return null;
        var el = null;
        var point = null;
        if (a.ref) {
            // A ref alone asks to bring the frame into view, which is the page's part.
            if (op !== 'scroll' || a.direction || a.to) el = resolve(a.ref);
        } else if (typeof a.x === 'number' && typeof a.y === 'number') {
            var hit = elementAt(a.x, a.y);
            el = hit.el;
            if (el && isOtherSiteFrame(el)) point = pointInFrame(el, hit.point);
        } else if (op === 'type' || op === 'pressKey') {
            el = focusedIn(document);
        }
        if (!el || !isOtherSiteFrame(el)) return null;
        if (a.ref && (/^(click|hover|type|pressKey|fill)$/.test(op) || (op === 'downloadTarget' && !a.pageOnly)))
            throw fail('unsupported_element', 'This is a frame of another site. Read it with browser_read_page and its ref, and use a ref from there.');
        return { path: framePath(el.contentWindow), x: point && point.x, y: point && point.y };
    }

    function roleOf(el) {
        var explicit = el.getAttribute('role');
        if (explicit) {
            explicit = explicit.trim().split(/\s+/)[0].toLowerCase();
            if (explicit && explicit !== 'presentation' && explicit !== 'none' && explicit !== 'generic') return explicit;
        }
        switch (el.tagName) {
            case 'A': return el.hasAttribute('href') ? 'link' : null;
            case 'BUTTON': case 'SUMMARY': return 'button';
            case 'INPUT': {
                var type = inputType(el);
                if (type === 'hidden') return null;
                if (type === 'checkbox' || type === 'radio') return type;
                if (BUTTON_INPUTS[type]) return 'button';
                if (type === 'range') return 'slider';
                if (type === 'search') return 'searchbox';
                if (type === 'file') return 'filechooser';
                return 'textbox';
            }
            case 'TEXTAREA': return 'textbox';
            case 'SELECT': return el.multiple ? 'listbox' : 'combobox';
            case 'OPTION': return 'option';
            case 'IMG': return 'image';
            case 'H1': case 'H2': case 'H3': case 'H4': case 'H5': case 'H6': return 'heading';
            case 'NAV': return 'navigation';
            case 'MAIN': return 'main';
            case 'HEADER': return 'banner';
            case 'FOOTER': return 'contentinfo';
            case 'ASIDE': return 'complementary';
            case 'FORM': return 'form';
            case 'ARTICLE': return 'article';
            case 'SECTION': return el.hasAttribute('aria-label') || el.hasAttribute('aria-labelledby') ? 'region' : null;
            case 'DIALOG': return 'dialog';
            case 'IFRAME': return 'iframe';
            case 'VIDEO': return 'video';
            case 'AUDIO': return 'audio';
            case 'CANVAS': return 'canvas';
            case 'svg': return 'image';
            default: return null;
        }
    }

    function isInteractive(el, role, style) {
        if (role && INTERACTIVE_ROLES[role]) return true;
        if (role === 'filechooser') return true;
        if ((el.tagName === 'VIDEO' || el.tagName === 'AUDIO') && el.hasAttribute('controls')) return true;
        if (el.isContentEditable && !(el.parentElement && el.parentElement.isContentEditable)) return true;
        if (el.hasAttribute('onclick')) return true;
        var tabIndex = el.getAttribute('tabindex');
        if (tabIndex !== null && tabIndex !== '-1') return true;
        // A pointer cursor marks what a script makes clickable. Around a link or a control it is only their wrapper.
        if (style.cursor === 'pointer') {
            var parent = el.parentElement;
            return (!parent || styleOf(parent).cursor !== 'pointer') && !hasInteractiveDescendant(el);
        }
        return false;
    }

    function textOf(el) {
        var text = el.innerText;
        if (text == null) text = el.textContent;
        return collapse(text);
    }

    function nameOf(el, role, contentNamed) {
        var label = el.getAttribute('aria-label');
        if (label && label.trim()) return label;
        var labelledBy = el.getAttribute('aria-labelledby');
        if (labelledBy) {
            var joined = collapse(labelledBy.split(/\s+/).map(function (id) {
                var target = el.ownerDocument.getElementById(id);
                return target ? textOf(target) : '';
            }).join(' '));
            if (joined) return joined;
        }
        var tag = el.tagName;
        if (tag === 'IMG' || tag === 'AREA') return el.getAttribute('alt') || el.getAttribute('title') || '';
        if (tag === 'svg') {
            var title = el.querySelector('title');
            return title ? collapse(title.textContent) : '';
        }
        if (tag === 'INPUT' && BUTTON_INPUTS[inputType(el)])
            return el.value || el.getAttribute('alt') || el.getAttribute('title') || inputType(el);
        if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') {
            var fromLabel = el.labels && el.labels.length ? textOf(el.labels[0]) : '';
            return fromLabel || el.getAttribute('placeholder') || el.getAttribute('title') || el.getAttribute('name') || '';
        }
        if (tag === 'IFRAME') return el.getAttribute('title') || el.getAttribute('name') || '';
        if (contentNamed) {
            var text = textOf(el);
            if (text) return text;
        }
        return el.getAttribute('title') || '';
    }

    function sensitiveKind(el) {
        if (el.tagName === 'INPUT' && inputType(el) === 'password') return 'a password';
        var autocomplete = (el.getAttribute('autocomplete') || '').toLowerCase();
        if (/(^|\s)(current-password|new-password|one-time-code)(\s|$)/.test(autocomplete)) return 'a password or sign-in code';
        if (/(^|\s)cc-[a-z-]+(\s|$)/.test(autocomplete)) return 'payment card details';
        return null;
    }

    // Links within the site are most of a page's outline, so they are written from the path on.
    function shortAddress(address) {
        try {
            var url = new URL(address);
            return url.origin === location.origin ? url.pathname + url.search + url.hash : address;
        } catch (e) {
            return address;
        }
    }

    function attributesOf(el, role) {
        var parts = [];
        var tag = el.tagName;
        if (role === 'heading') {
            var level = /^H[1-6]$/.test(tag) ? tag.charAt(1) : el.getAttribute('aria-level');
            if (level) parts.push('level=' + level);
        }
        if (tag === 'A' && el.hasAttribute('href')) parts.push('href=' + quote(shortAddress(el.href), ATTRIBUTE_LIMIT));
        if (tag === 'INPUT') {
            var type = inputType(el);
            if (type !== 'text') parts.push('type=' + type);
            if (type === 'checkbox' || type === 'radio') {
                if (el.checked) parts.push('checked');
            } else if (!BUTTON_INPUTS[type] && type !== 'file') {
                if (el.value) parts.push('value=' + (sensitiveKind(el) ? '"•••"' : quote(el.value, ATTRIBUTE_LIMIT)));
                var placeholder = el.getAttribute('placeholder');
                if (placeholder && !el.value) parts.push('placeholder=' + quote(placeholder, NAME_LIMIT));
            }
        } else if (tag === 'TEXTAREA') {
            if (el.value) parts.push('value=' + (sensitiveKind(el) ? '"•••"' : quote(el.value, ATTRIBUTE_LIMIT)));
        } else if (tag === 'SELECT') {
            var options = [];
            for (var i = 0; i < el.options.length && i < 30; i++) {
                var option = el.options[i];
                options.push((option.selected ? '*' : '') + clip(collapse(option.label || option.text), 60));
            }
            if (el.options.length > 30) options.push('…');
            parts.push('options=' + JSON.stringify(options));
        } else if (tag === 'IMG' || tag === 'VIDEO' || tag === 'AUDIO' || tag === 'IFRAME') {
            var source = el.currentSrc || el.src;
            if (source && source.slice(0, 5) !== 'data:') parts.push('src=' + quote(shortAddress(source), ATTRIBUTE_LIMIT));
            if (isOtherSiteFrame(el)) parts.push('other-site');
        }
        var ariaChecked = el.getAttribute('aria-checked');
        if (ariaChecked === 'true') parts.push('checked');
        var expanded = el.getAttribute('aria-expanded');
        if (expanded) parts.push('expanded=' + expanded);
        if (el.getAttribute('aria-selected') === 'true') parts.push('selected');
        if (el.getAttribute('aria-current') && el.getAttribute('aria-current') !== 'false') parts.push('current');
        if (el.disabled || el.getAttribute('aria-disabled') === 'true') parts.push('disabled');
        if (el.ownerDocument.activeElement === el) parts.push('focused');
        return parts;
    }

    function hasInteractiveDescendant(el) {
        return !!el.querySelector(INTERACTIVE_SELECTOR) || !!el.shadowRoot;
    }

    // One outline line of an element: role, name, ref, attributes.
    function describe(el, style) {
        style = style || styleOf(el);
        var role = roleOf(el);
        var interactive = isInteractive(el, role, style);
        var shown = role || (interactive ? (el.isContentEditable ? 'textbox' : 'clickable') : el.tagName.toLowerCase());
        var contentNamed = !!CONTENT_NAMED[shown] && !(shown === 'clickable' && hasInteractiveDescendant(el));
        var name = collapse(nameOf(el, role, contentNamed));
        var line = shown;
        if (name) line += ' ' + JSON.stringify(clip(name, NAME_LIMIT));
        line += ' [' + refOf(el) + ']';
        var attributes = attributesOf(el, role);
        if (attributes.length) line += ' ' + attributes.join(' ');
        return { line: line, name: name, role: shown, contentNamed: contentNamed && !!name, interactive: interactive };
    }

    function childrenOf(el) {
        if (el.shadowRoot) return el.shadowRoot.childNodes;
        if (el.tagName === 'SLOT') {
            var assigned = el.assignedNodes({ flatten: true });
            if (assigned.length) return assigned;
        }
        return el.childNodes;
    }

    function intersectsViewport(el) {
        var rect = el.getBoundingClientRect();
        if (rect.width === 0 && rect.height === 0) return null;
        var view = viewOf(el);
        return rect.bottom > 0 && rect.right > 0 && rect.top < view.innerHeight && rect.left < view.innerWidth;
    }

    // Walks the page into entries: { depth, line, el, text } where text entries carry the block that holds them.
    function collect(root, options) {
        var entries = [];
        var buffer = '';
        var bufferBlock = null;
        var visited = 0;
        var truncated = false;
        var includeText = options.mode !== 'interactive';

        function flush(depth) {
            var text = collapse(buffer);
            var block = bufferBlock;
            buffer = '';
            bufferBlock = null;
            if (text && includeText) entries.push({ depth: depth, text: text, el: block });
        }

        function walkChildren(el, depth, frames, visible) {
            var nodes = childrenOf(el);
            for (var i = 0; i < nodes.length; i++) walk(nodes[i], depth, el, frames, visible);
        }

        function push(depth, el, described) {
            entries.push({
                depth: depth, line: described.line, el: el, role: described.role, name: described.name,
                interactive: described.interactive
            });
        }

        function walk(node, depth, parent, frames, parentVisible) {
            if (truncated) return;
            if (++visited > MAX_NODES) {
                truncated = true;
                return;
            }
            if (node.nodeType === 3) {
                if (!parentVisible) return;
                if (node.nodeValue && /\S/.test(node.nodeValue)) {
                    buffer += node.nodeValue;
                    if (!bufferBlock) bufferBlock = parent;
                } else if (buffer) {
                    buffer += ' ';
                }
                return;
            }
            if (node.nodeType !== 1) return;
            var el = node;
            var tag = el.tagName;
            if (SKIPPED[tag]) return;
            if (tag === 'BR') {
                buffer += ' ';
                return;
            }
            if (el.hidden || el.getAttribute('aria-hidden') === 'true') return;
            var style = styleOf(el);
            if (style.display === 'none') return;
            // A hidden element can still hold children that turn visibility back on.
            var visible = style.visibility === 'visible';
            var cell = tag === 'TD' || tag === 'TH';
            var block = !cell && !/^(inline|contents|table-cell)/.test(style.display);
            if (block) flush(depth);
            else if (cell && buffer) buffer += ' | ';

            var role = roleOf(el);
            var interactive = visible && isInteractive(el, role, style);
            var emit = visible && (interactive || role === 'heading' || role === 'image' || role === 'iframe'
                || role === 'video' || role === 'audio' || role === 'canvas' || !!(role && LANDMARK_ROLES[role]));
            if (emit && tag === 'svg' && !interactive && !el.getAttribute('aria-label') && !el.querySelector('title')) emit = false;
            if (emit && options.viewportOnly && !frames && intersectsViewport(el) === false) emit = false;
            if (emit && options.mode === 'interactive' && !interactive) emit = false;
            if (emit && options.mode === 'text' && role !== 'heading') emit = false;

            if (tag === 'svg' || tag === 'VIDEO' || tag === 'AUDIO' || tag === 'CANVAS' || tag === 'SELECT' || tag === 'TEXTAREA'
                || tag === 'INPUT' || tag === 'IMG') {
                if (emit) {
                    flush(depth);
                    push(depth, el, describe(el, style));
                }
                return;
            }

            var described = null;
            if (emit) {
                flush(depth);
                described = describe(el, style);
                push(depth, el, described);
            }
            var inner = emit ? depth + 1 : depth;
            if (tag === 'IFRAME') {
                if (options.viewportOnly && !frames && intersectsViewport(el) === false) return;
                var frame = null;
                try { frame = el.contentDocument; } catch (e) { frame = null; }
                if (frame && frame.body) {
                    walkChildren(frame.body, inner, true, true);
                    flush(inner);
                }
            } else if (tag === 'DETAILS' && !el.open) {
                // A closed disclosure renders its summary only.
                var summary = el.querySelector(':scope > summary');
                if (summary) walk(summary, inner, el, frames, visible);
                flush(inner);
            } else if (!described || !described.contentNamed || hasInteractiveDescendant(el)) {
                walkChildren(el, inner, frames, visible);
                if (emit || block) flush(inner);
            }
        }

        if (root.nodeType === 9) root = root.body || root.documentElement;
        if (root) {
            walk(root, 0, root.parentElement, false, true);
            flush(0);
        }
        return { entries: entries, truncated: truncated };
    }

    function inViewportRect(el) {
        var rect = el.getBoundingClientRect();
        var view = viewOf(el);
        return rect.width > 0 && rect.height > 0 && rect.bottom > 0 && rect.right > 0
            && rect.top < view.innerHeight && rect.left < view.innerWidth;
    }

    // Leaves out what is nested deeper, and counts it on the entry it is in.
    function limitDepth(entries, depth) {
        var shown = [];
        entries.forEach(function (entry) {
            var last = shown[shown.length - 1];
            if (entry.depth <= depth || !last) shown.push(entry);
            else last.inside = (last.inside || 0) + 1;
        });
        return shown;
    }

    // Where an element is in the viewport, for a click at a point or a place in a screenshot. One that an area around it
    // has scrolled out of sight is nowhere.
    function boxOf(el) {
        var box = viewportRect(el);
        var left = Math.round(box.left);
        var top = Math.round(box.top);
        var width = Math.round(box.right) - left;
        var height = Math.round(box.bottom) - top;
        return width > 0 && height > 0 ? ' box=' + [left, top, width, height].join(',') : '';
    }

    function formatEntry(entry, mode, boxes) {
        var indent = new Array(entry.depth + 1).join('  ');
        var inside = entry.inside ? ' (+' + entry.inside + ' inside)' : '';
        if (entry.line) {
            if (mode !== 'text') return indent + entry.line + (boxes ? boxOf(entry.el) : '') + inside;
            return '#' + ' ' + (entry.name || '');
        }
        if (mode === 'text') return entry.text;
        var text = entry.text;
        if (text.length > TEXT_LIMIT) text = text.slice(0, TEXT_LIMIT) + '… (+' + (text.length - TEXT_LIMIT) + ' more characters; read with mode "text")';
        return indent + 'text ' + JSON.stringify(text) + inside;
    }

    function pageInfo() {
        var scroller = document.scrollingElement || document.documentElement;
        return {
            url: location.href,
            title: document.title,
            readyState: document.readyState,
            scrollX: Math.round(window.scrollX),
            scrollY: Math.round(window.scrollY),
            viewportWidth: window.innerWidth,
            viewportHeight: window.innerHeight,
            pageWidth: scroller ? scroller.scrollWidth : 0,
            pageHeight: scroller ? scroller.scrollHeight : 0
        };
    }

    // Cuts a line into pieces, never between the two halves of one character.
    function piecesOf(line) {
        var pieces = [];
        var from = 0;
        do {
            var to = Math.min(from + PIECE_LIMIT, line.length);
            if (to < line.length && line.charCodeAt(to - 1) >= 0xD800 && line.charCodeAt(to - 1) <= 0xDBFF) to--;
            pieces.push({ text: line.slice(from, to), continues: from > 0 });
            from = to;
        } while (from < line.length);
        return pieces;
    }

    function readPage(a) {
        var mode = a.mode || 'all';
        var root = a.ref ? resolve(a.ref) : document;
        var collected = collect(root, { mode: mode, viewportOnly: !!a.viewportOnly });
        var entries = collected.entries;
        if (a.viewportOnly) {
            entries = entries.filter(function (entry) {
                return entry.line || !entry.el || entry.el.ownerDocument !== document || inViewportRect(entry.el);
            });
        }
        if (typeof a.depth === 'number' && mode !== 'text') entries = limitDepth(entries, a.depth);
        var start = Math.max(0, a.cursor | 0);
        var limit = a.maxChars | 0;
        var pieces = [];
        entries.forEach(function (entry) { pieces.push.apply(pieces, piecesOf(formatEntry(entry, mode, a.boxes))); });
        var content = '';
        var index = start;
        for (; index < pieces.length; index++) {
            var piece = pieces[index];
            // A long line goes on where the part before it stopped, with no line break inside it.
            var added = (index > start && !piece.continues ? '\n' : '') + piece.text;
            if (index > start && content.length + added.length > limit) break;
            content += added;
        }
        return {
            page: pageInfo(),
            content: content,
            cursor: start,
            nextCursor: index < pieces.length ? index : null,
            totalLines: pieces.length,
            truncated: collected.truncated
        };
    }

    function rectOf(el) {
        var rect = el.getBoundingClientRect();
        return { x: Math.round(rect.left), y: Math.round(rect.top), width: Math.round(rect.width), height: Math.round(rect.height) };
    }

    function match(el, line) {
        return { ref: refOf(el), element: line, rect: rectOf(el), inViewport: el.ownerDocument === document && inViewportRect(el) };
    }

    function find(a) {
        var limit = a.limit | 0;
        var matches = [];
        var total = 0;
        var root = a.ref ? resolve(a.ref) : document;
        if (a.selector) {
            var found;
            try {
                found = root.querySelectorAll(a.selector);
            } catch (e) {
                throw fail('invalid_selector', 'The selector is not valid CSS: ' + e.message);
            }
            total = found.length;
            for (var i = 0; i < found.length && matches.length < limit; i++) matches.push(match(found[i], describe(found[i]).line));
            return { page: pageInfo(), matches: matches, total: total };
        }
        var query = collapse(a.query).toLowerCase();
        if (!query) throw fail('invalid_argument', 'query must not be empty.');
        var entries = collect(root, { mode: 'all' }).entries;
        var seen = new Set();
        var interactive = [];
        var other = [];
        // An address or a value that holds the text counts for less than a name that does.
        var byAttribute = [];
        entries.forEach(function (entry) {
            var haystack = (entry.line ? entry.line.replace(/ \[(f\d+)?e\d+[a-z]{3}\]/, '') : entry.text).toLowerCase();
            var position = haystack.indexOf(query);
            if (position < 0 || !entry.el || seen.has(entry.el)) return;
            seen.add(entry.el);
            total++;
            if (entry.line) {
                var named = (entry.name || '').toLowerCase().indexOf(query) >= 0;
                (!named ? byAttribute : entry.interactive ? interactive : other).push({ el: entry.el, line: entry.line });
            } else {
                var from = Math.max(0, position - 80);
                var snippet = (from > 0 ? '…' : '') + entry.text.slice(from, position + query.length + 120)
                    + (position + query.length + 120 < entry.text.length ? '…' : '');
                other.push({ el: entry.el, line: 'text ' + JSON.stringify(snippet) + ' [' + refOf(entry.el) + ']' });
            }
        });
        interactive.concat(other, byAttribute).slice(0, limit).forEach(function (item) { matches.push(match(item.el, item.line)); });
        return { page: pageInfo(), matches: matches, total: total };
    }

    function deepElementFromPoint(doc, x, y) {
        var el = doc.elementFromPoint(x, y);
        while (el && el.shadowRoot) {
            var inner = el.shadowRoot.elementFromPoint(x, y);
            if (!inner || inner === el) break;
            el = inner;
        }
        return el;
    }

    // A point of a frame element as the frame's own viewport counts it.
    function pointInFrame(frame, point) {
        var inner = innerBox(frame);
        var style = styleOf(frame);
        return {
            x: (point.x - inner.left) / inner.scaleX - (parseFloat(style.paddingLeft) || 0),
            y: (point.y - inner.top) / inner.scaleY - (parseFloat(style.paddingTop) || 0)
        };
    }

    // The element at a point of the viewport, looked for in the frames of the same site too, and the point in its document.
    function elementAt(x, y) {
        var point = { x: x, y: y };
        var el = deepElementFromPoint(document, x, y);
        while (el && (el.tagName === 'IFRAME' || el.tagName === 'FRAME') && !isOtherSiteFrame(el) && el.contentDocument) {
            var inside = pointInFrame(el, point);
            var next = deepElementFromPoint(el.contentDocument, inside.x, inside.y);
            if (!next) break;
            el = next;
            point = inside;
        }
        return { el: el, point: point };
    }

    function focusedIn(doc) {
        var active = doc.activeElement;
        // A shadow root and a frame have a focus of their own; a frame of another site does not show it.
        for (var inner = active; inner;) {
            active = inner;
            inner = (active.shadowRoot && active.shadowRoot.activeElement)
                || (active.tagName === 'IFRAME' && active.contentDocument && active.contentDocument.activeElement);
        }
        return active || doc.body;
    }

    function refuseSensitive(el) {
        var kind = sensitiveKind(el);
        if (kind) throw fail('sensitive_field', 'This field takes ' + kind + '. The agent does not type it; ask the user to enter it in the browser tab.');
    }

    function targetOf(a, allowFocused) {
        if (a.ref) return { el: resolve(a.ref), point: null };
        if (typeof a.x === 'number' && typeof a.y === 'number') {
            var hit = elementAt(a.x, a.y);
            if (!hit.el) throw fail('no_element', 'There is no element at (' + a.x + ', ' + a.y + ').');
            return hit;
        }
        if (allowFocused) return { el: focusedIn(document), point: null };
        throw fail('invalid_argument', 'Pass ref, or x and y.');
    }

    function isDisabled(el) {
        return !!el.disabled || el.getAttribute('aria-disabled') === 'true';
    }

    function fire(el, type, Constructor, init) {
        return el.dispatchEvent(new Constructor(type, init));
    }

    function focusTarget(el) {
        for (var current = el; current && current.nodeType === 1; current = current.parentElement) {
            if (current.tabIndex >= 0 || current.isContentEditable) return current;
        }
        return null;
    }

    // Where a pointer action lands: the element, scrolled into view, the point in it, and what covers that point.
    function pointerTarget(a) {
        var target = targetOf(a, false);
        var el = target.el;
        var doc = el.ownerDocument;
        var view = viewOf(el);
        var point = target.point;
        if (!point) {
            if (!inViewportRect(el)) el.scrollIntoView({ block: 'center', inline: 'center' });
            var rect = el.getBoundingClientRect();
            point = {
                x: Math.min(Math.max(rect.left + rect.width / 2, 0), Math.max(view.innerWidth - 1, 0)),
                y: Math.min(Math.max(rect.top + rect.height / 2, 0), Math.max(view.innerHeight - 1, 0))
            };
        }
        var top = deepElementFromPoint(doc, point.x, point.y);
        return {
            el: el, doc: doc, view: view, point: point,
            obscuredBy: top && top !== el && !el.contains(top) && !top.contains(el) ? describe(top).line : null
        };
