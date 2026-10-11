using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Beutl.CefWorker.Interop;

namespace Beutl.CefWorker.Hosting;

/// <summary>What a page is opened with.</summary>
internal sealed record PageOptions(
    string RootDirectory,
    string EntryFile,
    int Width,
    int Height,
    float DeviceScaleFactor,
    string? VariablesJson,
    TimeSpan ReadyTimeout,
    TimeSpan FrameTimeout,
    bool SharedTextures = false);

/// <summary>What opening a page learned about it.</summary>
internal sealed record PageInfo(
    bool HasFrameContract,
    double? Duration,
    string? DeclarationsJson,
    IReadOnlyList<string> Warnings,
    double LoadMilliseconds,
    string? SharedTextureKind = null);

/// <summary>The parts of a composition's page that a render draws: its clips by <c>id</c>, and the page without its clips.</summary>
internal sealed record ClipSelection(bool IncludePage, IReadOnlyList<string> ClipIds)
{
    /// <summary>What a clip id of a request that names one part stands for: empty is the page alone, null is the whole page.</summary>
    public static ClipSelection? FromClipId(string? clipId)
        => clipId is null ? null : clipId.Length == 0 ? new ClipSelection(true, []) : new ClipSelection(false, [clipId]);
}

/// <summary>What the page says of one top-level timed clip.</summary>
/// <param name="Id">The <c>id</c> of the clip.</param>
/// <param name="PaintOrder">
/// Where the browser paints the clip among the clips it paints: 1 for the lowest, and a greater one is above. 0 for a clip that the page
/// has and that paints nothing, such as one that is not displayed or is hidden.
/// </param>
/// <param name="StackingContext">Whether the clip's element is a stacking context, which the snapshot says.</param>
/// <param name="Style">What the clip's style does to what is behind it, when the query asked for it and the element is there.</param>
internal sealed record PageClipFact(string Id, int PaintOrder, bool StackingContext = false, PageClipStyle? Style = null);

/// <summary>
/// What the style of a clip says about what is behind it, as the browser computes it after the seek. See <c>HtmlClipFact</c> for what each
/// field is.
/// </summary>
internal sealed record PageClipStyle(
    string MixBlendMode,
    string BackdropFilter,
    double Opacity,
    double[] Box,
    double[] Radii,
    bool BackdropRoot,
    bool ShapedBox,
    bool DescendantBlend,
    bool DescendantBackdrop);
/// <summary>Where the browser laid out one element of a page, and what it does to it that a timeline cannot do.</summary>
internal sealed record PageClipMeasure(
    string ClipId,
    bool Found,
    string Tag,
    bool Visible,
    double[] Box,
    double[] Matrix,
    double[] Content,
    string ObjectFit,
    string ObjectPosition,
    double Opacity,
    double NaturalWidth,
    double NaturalHeight,
    string[] Unsupported);

internal sealed record PageMeasureResult(IReadOnlyList<PageClipMeasure> Clips, IReadOnlyList<string> Warnings);

/// <summary>
/// A picture that goes behind the clips of one render: unmultiplied RGBA in sRGB, row by row from the top, in the shared memory that the host
/// filled. It is served to the page for as long as the render lasts, and read where it lies.
/// </summary>
internal sealed class PageBackdrop(nint pointer, int width, int height)
{
    public nint Pointer { get; } = pointer;

    public int Width { get; } = width;

    public int Height { get; } = height;

    public int Length { get; } = checked(width * height * 4);
}

/// <summary>One rendered frame: the pixels were written to the buffer the caller handed in.</summary>
/// <param name="Stamp">
/// What names the frame in a later request that asks whether the page is as it was when it drew it; 0 when the page cannot tell at this time.
/// </param>
/// <param name="Unchanged">
/// The page is as it was when it drew the frame that the request named, so nothing was drawn and the target holds nothing of this request.
/// </param>
internal sealed record PageFrameResult(
    int PixelWidth,
    int PixelHeight,
    double SeekMilliseconds,
    double PaintMilliseconds,
    IReadOnlyList<string> Warnings,
    SharedTextureFrame? SharedTexture = null,
    long Stamp = 0,
    bool Unchanged = false);

/// <summary>
/// One page in an off-screen browser: it is opened once, then asked for its frame at a time.
/// </summary>
/// <remarks>
/// <para>
/// A frame is the page's own doing: <c>window.__hf.seek(t)</c> puts it at <c>t</c>, the worker waits for fonts, images
/// and pending seeks, then sends the browser the begin frame that paints it. The browser paints no frame of its own
/// accord, so nothing of the page moves between requests.
/// </para>
/// <para>Everything here runs on the CEF thread; <see cref="CefMainThread"/> is the scheduler.</para>
/// </remarks>
[ExcludeFromCodeCoverage(Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs run without CEF.")]
internal sealed class PageSession : IPageEvents
{
    private const int PaintElementView = 0;

    // Seeks the page and waits for what the seek leaves pending. HyperFrames calls the same entry point without
    // waiting for a result; a page that returns a promise is waited for, and the runtime's own completion hook is too.
    private const string SeekScript = """
        (async function (t) {
          var failure = null;
          var hf = window.__hf;
          try {
            if (hf && typeof hf.seek === 'function') {
              var r = hf.seek(t);
              if (r && typeof r.then === 'function') await r;
            }
            if (typeof window.__hfWaitForSeekCompletion === 'function') await window.__hfWaitForSeekCompletion();
          } catch (e) { failure = String((e && e.stack) || e); }
          try { if (document.fonts && document.fonts.ready) await document.fonts.ready; } catch (e) { }
          var pending = [];
          var images = document.images || [];
          for (var i = 0; i < images.length; i++) {
            var img = images[i];
            if (!img.complete) {
              pending.push(new Promise(function (resolve) {
                img.addEventListener('load', resolve, { once: true });
                img.addEventListener('error', resolve, { once: true });
              }));
            } else if (img.decode) {
              pending.push(img.decode().catch(function () { }));
            }
          }
          var media = document.querySelectorAll('video,audio');
          for (var j = 0; j < media.length; j++) {
            var m = media[j];
            if (m.seeking) {
              pending.push(new Promise(function (resolve) { m.addEventListener('seeked', resolve, { once: true }); setTimeout(resolve, 2000); }));
            }
          }
          if (pending.length) await Promise.all(pending);
          // The length that the page has by now: a page reads its variables while it loads, so a seek after a load for new values is the
          // first moment that the length that comes from them can be read. The page's own object is read again, as a page can replace it.
          var duration = null;
          var hasSeek = false;
          try {
            var latest = window.__hf;
            hasSeek = !!(latest && typeof latest.seek === 'function');
            if (latest && typeof latest.duration === 'number' && isFinite(latest.duration)) duration = latest.duration;
          } catch (e) { }
          return { failure: failure, duration: duration, hasSeek: hasSeek };
        })(
        """;

    // Two animation frames of the worker's own: the page's are the ones its scripts ask for, which the watch of the document counts.
    private const string BarrierScript = "(function () { var b = window.__beutl; if (b) return b.barrier(); return new Promise(function (resolve) { var w = window.__beutlChangeWatch; var raf = w ? w.frame : function (f) { return requestAnimationFrame(f); }; raf(function () { raf(function () { resolve(true); }); }); }); })()";

    // Pre-installed helpers for seeking, clip isolation, style inspection and frame barriers: compiled once per document so a frame
    // does not re-send and re-parse thousands of bytes of JavaScript, and collapses seek + isolation + change probe into one CDP call.
    private const string PageHelpersScript = """
        (function () {
          var name = '__beutl';
          if (Object.prototype.hasOwnProperty.call(window, name)) return;
          var findClips = function () {
            var root = document.querySelector('[data-composition-id]') || document.body;
            var found = [];
            if (!root) return found;
            var seen = {};
            var all = root.querySelectorAll('[data-start]');
            for (var i = 0; i < all.length; i++) {
              var el = all[i];
              var id = el.getAttribute('id');
              if (el === root || !id || seen[id] === true) continue;
              var nested = false;
              for (var p = el.parentElement; p && p !== root; p = p.parentElement) {
                if (p.hasAttribute('data-start') || p.hasAttribute('data-composition-id')) { nested = true; break; }
              }
              if (nested) continue;
              seen[id] = true;
              found.push({ id: id, element: el });
            }
            return found;
          };
          // The browser plays no animated picture by itself (see CefHost): an <img> that holds such a file is given a still picture of the
          // time of the seek, which is made when a time first asks for it.
          var files = new Map();     // the address of a file -> a promise of its pictures, or of null where it does not move
          var shown = new WeakMap(); // an <img> -> the file it holds, and the src it was last seen or left with
          var made = new Map();      // a file and an index -> the still picture, the one used least lately first
          var madeBytes = 0;
          var fileCount = 0;
          // A file is read as a stream, and the decoder says from its first bytes whether it moves: a still one is not read to its end.
          var read = async function (url) {
            try {
              if (!/^(data|blob):/.test(url) && url.indexOf(location.origin + '/') !== 0) return null;
              var response = await fetch(url);
              var type = (response.headers.get('content-type') || '').split(';')[0].trim();
              if (!/^image\/(gif|a?png|webp|avif)$/.test(type)) { response.body.cancel(); return null; }
              var decoder = new ImageDecoder({ data: response.body, type: type });
              await decoder.tracks.ready;
              var track = decoder.tracks.selectedTrack;
              if (track && track.animated) {
                // How many pictures it holds and how often it plays are right only once the whole file is in.
                await decoder.completed;
                if (track.frameCount > 1) return { id: ++fileCount, decoder: decoder, count: track.frameCount, plays: track.repetitionCount + 1, ends: [] };
              }
              decoder.close();
              return null;
            } catch (e) { return null; }
          };
          // The index of the picture that shows after that many microseconds; ends[i] is when picture i of a round makes way for the next.
          // The file is decoded no further than the time has got.
          var indexAt = async function (file, time) {
            var ends = file.ends;
            while (ends.length < file.count && !(time < ends[ends.length - 1])) {
              var frame = (await file.decoder.decode({ frameIndex: ends.length })).image;
              // A picture that asks for 10 ms or less stays 100 ms, as the browser shows it.
              var stays = frame.duration > 10000 ? frame.duration : 100000;
              frame.close();
              ends.push((ends.length ? ends[ends.length - 1] : 0) + stays);
            }
            var round = ends[ends.length - 1];
            if (ends.length === file.count) {
              if (time >= round * file.plays) return file.count - 1;
              time %= round;
            }
            return ends.findIndex(function (end) { return time < end; });
          };
          // The address of the still picture. Those used lately are kept, up to 64 MiB of them, so that a loop does not make them again.
          var still = async function (file, index) {
            var key = index + ' ' + file.id;
            var one = made.get(key);
            if (one) {
              made.delete(key);
            } else {
              var frame = (await file.decoder.decode({ frameIndex: index })).image;
              var canvas = document.createElement('canvas');
              canvas.width = frame.displayWidth;
              canvas.height = frame.displayHeight;
              canvas.getContext('2d').drawImage(frame, 0, 0);
              frame.close();
              // toDataURL encodes at once. convertToBlob and toBlob wait for the browser to be idle, which a page that is drawn frame by
              // frame never is, and then take a second each. The blob keeps the src of the <img> short.
              var blob = await (await fetch(canvas.toDataURL())).blob();
              one = { url: URL.createObjectURL(blob), bytes: blob.size };
              madeBytes += blob.size;
            }
            made.set(key, one);
            while (madeBytes > 64 * 1048576 && made.size > 1) {
              var oldest = made.keys().next().value;
              madeBytes -= made.get(oldest).bytes;
              URL.revokeObjectURL(made.get(oldest).url);
              made.delete(oldest);
            }
            return one.url;
          };
          var compositionOf = function (element) { return element.parentElement && element.parentElement.closest('[data-composition-id]'); };
          // The start of a timed element in its composition, as HtmlCompositionReader reads data-start: seconds, or the end of another clip
          // of that composition by its id with seconds added or taken off ("intro + 0.5"), never before 0. NaN where it cannot be told, as
          // for a clip that follows itself.
          var startIn = function (element, depth) {
            var text = (element.getAttribute('data-start') || '').trim();
            var seconds = Number(text);
            if (!isFinite(seconds)) {
              var reference = /^([\w.:-]+)(?:\s*([+-])\s*(\d*\.?\d+))?$/.exec(text);
              var composition = compositionOf(element);
              var followed = reference && depth < 1000
                && Array.from((composition || document).querySelectorAll('[id="' + reference[1] + '"][data-start]'))
                  .find(function (clip) { return compositionOf(clip) === composition; });
              if (!followed) return NaN;
              seconds = startIn(followed, depth + 1) + (Number(followed.getAttribute('data-duration')) || 0)
                + (reference[2] ? Number(reference[2] + reference[3]) : 0);
            }
            return Math.max(0, seconds);
          };
          // The start of a timed element in the time of the page: what is inside a nested composition counts from the start of that
          // composition. The root's time is the page's.
          var startOf = function (element) {
            var start = startIn(element, 0) || 0;
            for (var c = compositionOf(element); c && compositionOf(c); c = compositionOf(c)) start += startIn(c, 0) || 0;
            return start;
          };
          // Gives each such <img> the picture of the time, counted from the start of the closest clip that holds it.
          var pictures = async function (t) {
            var images = Array.from(document.images);
            // Each file is asked about once, all of them together.
            var found = await Promise.all(images.map(function (img) {
              var src = img.getAttribute('src');
              var record = shown.get(img);
              if (!record || src !== record.src) {
                // The page gave it this one.
                record = { url: src ? img.src : '', src: src };
                shown.set(img, record);
              }
              if (!record.url) return null;
              var file = files.get(record.url);
              if (!file) files.set(record.url, file = read(record.url));
              return file;
            }));
            for (var i = 0; i < images.length; i++) {
              if (!found[i]) continue;
              try {
                var timed = images[i].closest('[data-start]');
                var url = await still(found[i], await indexAt(found[i], Math.round((t - (timed ? startOf(timed) : 0)) * 1e6)));
                var held = shown.get(images[i]);
                // A src that the page set while this waited is left as it is: the next seek reads it.
                if (url === held.src || images[i].getAttribute('src') !== held.src) continue;
                held.src = url;
                images[i].src = url;
                await images[i].decode();
              } catch (e) { }
            }
          };
          var seek = async function (t) {
            var failure = null;
            var hf = window.__hf;
            try {
              if (hf && typeof hf.seek === 'function') {
                var r = hf.seek(t);
                if (r && typeof r.then === 'function') await r;
              }
              if (typeof window.__hfWaitForSeekCompletion === 'function') await window.__hfWaitForSeekCompletion();
            } catch (e) { failure = String((e && e.stack) || e); }
            try { if (document.fonts && document.fonts.ready) await document.fonts.ready; } catch (e) { }
            try { await pictures(t); } catch (e) { }
            var pending = [];
            var images = document.images || [];
            for (var i = 0; i < images.length; i++) {
              var img = images[i];
              if (!img.complete) {
                pending.push(new Promise(function (resolve) {
                  img.addEventListener('load', resolve, { once: true });
                  img.addEventListener('error', resolve, { once: true });
                }));
              } else if (img.decode) {
                pending.push(img.decode().catch(function () { }));
              }
            }
            var media = document.querySelectorAll('video,audio');
            for (var j = 0; j < media.length; j++) {
              var m = media[j];
              if (m.seeking) {
                pending.push(new Promise(function (resolve) { m.addEventListener('seeked', resolve, { once: true }); setTimeout(resolve, 2000); }));
              }
            }
            if (pending.length) await Promise.all(pending);
            var duration = null;
            var hasSeek = false;
            try {
              var latest = window.__hf;
              hasSeek = !!(latest && typeof latest.seek === 'function');
              if (latest && typeof latest.duration === 'number' && isFinite(latest.duration)) duration = latest.duration;
            } catch (e) { }
            return { failure: failure, duration: duration, hasSeek: hasSeek };
          };
          var quote = function (s) { return '[id="' + s.replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"]'; };
          var isolate = function (spec) {
            var w = window.__beutlChangeWatch;
            if (w) w.begin();
            try {
              var id = 'hf-clip-isolation';
              var old = document.getElementById(id);
              if (old) old.remove();
              if (spec === null) return false;
              var clips = findClips();
              var named = {};
              for (var n = 0; n < spec.clips.length; n++) named[spec.clips[n]] = true;
              var css;
              if (spec.page) {
                var hidden = clips.filter(function (c) { return named[c.id] !== true; });
                if (hidden.length === 0) return false;
                css = hidden.map(function (c) { return quote(c.id) + ', ' + quote(c.id) + ' *'; }).join(', ') + ' { visibility: hidden !important; }';
              } else {
                var shown = clips.filter(function (c) { return named[c.id] === true; });
                var except = shown.map(function (c) { var q = quote(c.id); return ':not(' + q + '):not(' + q + ' *)'; }).join('');
                css = 'html, html *' + except + ' { visibility: hidden !important; } html, body { background: transparent !important; }';
                for (var k = 0; k < shown.length; k++) {
                  css += ' ' + quote(shown[k].id) + ' { visibility: ' + getComputedStyle(shown[k].element).visibility + ' !important; }';
                }
              }
              var style = document.createElement('style');
              style.id = id;
              style.textContent = css;
              (document.head || document.documentElement).appendChild(style);
              return true;
            } finally {
              if (w) w.end();
            }
          };
          var styles = function (ids) {
            var none = function (v) { return v === undefined || v === null || v === '' || v === 'none'; };
            var scrollX = window.scrollX || 0;
            var scrollY = window.scrollY || 0;
            var radius = function (value, width, height) {
              var parts = String(value || '0').split(/\s+/);
              var one = function (text, basis) {
                var n = parseFloat(text);
                if (!isFinite(n)) return 0;
                return /%$/.test(text) ? n * basis / 100 : n;
              };
              return [one(parts[0], width), one(parts.length > 1 ? parts[1] : parts[0], height)];
            };
            var one = function (text) { return Math.abs(parseFloat(text) - 1) < 1e-6; };
            var turned = function (cs) {
              if (!none(cs.rotate) || !none(cs.perspective) || cs.transformStyle === 'preserve-3d') return true;
              if (!none(cs.scale) && !String(cs.scale).split(/\s+/).every(one)) return true;
              if (cs.zoom !== undefined && !one(cs.zoom)) return true;
              if (none(cs.transform)) return false;
              var m = /^matrix\(([^)]*)\)$/.exec(cs.transform);
              if (!m) return true;
              var v = m[1].split(',').map(parseFloat);
              return Math.abs(v[1]) > 1e-6 || Math.abs(v[2]) > 1e-6 || !one(v[0]) || !one(v[3]);
            };
            var out = [];
            for (var i = 0; i < ids.length; i++) {
              var el = document.getElementById(ids[i]);
              if (!el) continue;
              var cs = getComputedStyle(el);
              var r = el.getBoundingClientRect();
              var backdrop = cs.backdropFilter;
              if (none(backdrop)) backdrop = cs.webkitBackdropFilter;
              var radii = [];
              var corners = [cs.borderTopLeftRadius, cs.borderTopRightRadius, cs.borderBottomRightRadius, cs.borderBottomLeftRadius];
              for (var c = 0; c < corners.length; c++) {
                var pair = radius(corners[c], r.width, r.height);
                radii.push(pair[0], pair[1]);
              }
              var opacity = 1;
              var shaped = false;
              for (var up = el; up && up.nodeType === 1; up = up.parentElement) {
                var ucs = up === el ? cs : getComputedStyle(up);
                var o = parseFloat(ucs.opacity);
                if (isFinite(o)) opacity *= o;
                if (turned(ucs)) shaped = true;
                if (up === el && (!none(ucs.clipPath) || !none(ucs.maskImage) || !none(ucs.webkitMaskImage))) shaped = true;
              }
              var will = cs.willChange || '';
              var root = parseFloat(cs.opacity) < 1 || !none(cs.filter) || !none(cs.maskImage) || !none(cs.webkitMaskImage) || !none(cs.clipPath)
                || !none(backdrop) || cs.mixBlendMode !== 'normal' || /opacity|filter|mask|clip-path|backdrop-filter|mix-blend-mode/.test(will);
              var blend = false;
              var deep = false;
              var all = el.getElementsByTagName('*');
              for (var k = 0; k < all.length && !(blend && deep); k++) {
                var d = getComputedStyle(all[k]);
                if (d.mixBlendMode !== 'normal') blend = true;
                if (!none(d.backdropFilter) || !none(d.webkitBackdropFilter)) deep = true;
              }
              out.push({
                id: ids[i], blend: cs.mixBlendMode || 'normal', backdrop: none(backdrop) ? '' : String(backdrop), opacity: opacity,
                box: [r.left + scrollX, r.top + scrollY, r.width, r.height], radii: radii, backdropRoot: root, shaped: shaped,
                descendantBlend: blend, descendantBackdrop: deep
              });
            }
            return out;
          };
          var api = {
            seek: seek,
            isolate: isolate,
            prepareFrame: async function (t, doSeek, applyIsolation, spec, doProbe, expectedDoc, expectedEpoch, expectedTimeoutTicks) {
              var w = window.__beutlChangeWatch;
              var reused = false;
              var preProbe = null;
              if (!doSeek && w && typeof expectedDoc === 'string' && typeof expectedEpoch === 'number' && typeof expectedTimeoutTicks === 'number') {
                preProbe = w.probe();
                if (preProbe && preProbe.stable && preProbe.doc === expectedDoc && preProbe.epoch === expectedEpoch && w.timeoutTicks() === expectedTimeoutTicks) {
                  reused = true;
                } else {
                  doSeek = true;
                  preProbe = null;
                }
              } else if (!doSeek) {
                doSeek = true;
              }
              var s = doSeek ? await seek(t) : null;
              var isolated = applyIsolation ? isolate(spec) : null;
              var probe = doProbe && w ? (reused ? preProbe : w.probe()) : null;
              return { failure: s ? s.failure : null, duration: s ? s.duration : null, hasSeek: s ? s.hasSeek : false, sought: doSeek, isolated: isolated, probe: probe };
            },
            prepareQuery: async function (t, clearIsolation, includeStyles, doProbe) {
              var s = await seek(t);
              if (clearIsolation) isolate(null);
              var ids = findClips().map(function (c) { return c.id; });
              var st = includeStyles && ids.length ? styles(ids) : null;
              var w = window.__beutlChangeWatch;
              var probe = doProbe && w ? w.probe() : null;
              var timeoutTicks = doProbe && w ? w.timeoutTicks() : -1;
              return { failure: s.failure, duration: s.duration, hasSeek: s.hasSeek, ids: ids, styles: st, probe: probe, timeoutTicks: timeoutTicks };
            },
            barrier: function () {
              return new Promise(function (resolve) {
                var w = window.__beutlChangeWatch;
                var raf = w ? w.frame : function (f) { return requestAnimationFrame(f); };
                raf(function () { raf(function () { resolve(true); }); });
              });
            }
          };
          Object.defineProperty(window, name, { value: api, writable: false, configurable: false, enumerable: false });
        })();
        """;

    private const string ReadyScript = """
        (function () {
          if (typeof window.__hfStartupError === 'string') return { error: window.__hfStartupError };
          var hf = window.__hf;
          return { ready: !!(hf && typeof hf.seek === 'function' && hf.duration > 0), hasSeek: !!(hf && typeof hf.seek === 'function'),
                   duration: hf && typeof hf.duration === 'number' ? hf.duration : null,
                   complete: document.readyState === 'complete', url: location.href };
        })()
        """;

    private const string DeclarationsScript = """
        (function () {
          var found = [];
          // The document element matches the selector as well, and comes first.
          var nodes = [].slice.call(document.querySelectorAll('[data-composition-variables]'));
          for (var i = 0; i < nodes.length; i++) {
            var raw = nodes[i].getAttribute('data-composition-variables');
            if (raw) found.push(raw);
          }
          return found;
        })()
        """;

    // The top-level timed clips of a composition: the elements that have an id and a data-start and that no other timed element or
    // composition holds, in the root (the outermost data-composition-id, or the body); the editor's reader of compositions says the same.
    // Each is its id and its element, in the order of the document.
    private const string FindClipsFunction = """
        var findClips = function () {
          var root = document.querySelector('[data-composition-id]') || document.body;
          var found = [];
          if (!root) return found;
          var seen = {};
          var all = root.querySelectorAll('[data-start]');
          for (var i = 0; i < all.length; i++) {
            var el = all[i];
            var name = el.getAttribute('id');
            if (el === root || !name || seen[name] === true) continue;
            var nested = false;
            for (var p = el.parentElement; p && p !== root; p = p.parentElement) {
              if (p.hasAttribute('data-start') || p.hasAttribute('data-composition-id')) { nested = true; break; }
            }
            if (nested) continue;
            seen[name] = true;
            found.push({ id: name, element: el });
          }
          return found;
        };
        """;

    // Draws some of the top-level timed clips of a composition, and the page itself or not, and hides the rest. Given
    // { page, clips: [ids] }: with the page, only the clips that are not named are hidden, which leaves the page and the named clips as
    // they compose; without it, everything that is not a named clip or inside one is hidden, the root and the body with their
    // backgrounds included, and each clip keeps the visibility that the page gave it, so a page that hides a clip outside its window
    // still does. A clip that the page does not have is not drawn. Given null, the style is taken away. A style sheet does it, and
    // not the elements' own style, so what a page sets while it seeks is left as it is.
    private const string IsolationStyleHead = """
        (function (spec) {
          var id = 'hf-clip-isolation';
          var old = document.getElementById(id);
          if (old) old.remove();
          if (spec === null) return 0;
        """;

    private const string IsolationStyleBody = """
          var clips = findClips();
          var quote = function (name) { return '[id="' + name.replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"]'; };
          var named = {};
          for (var n = 0; n < spec.clips.length; n++) named[spec.clips[n]] = true;
          var css;
          if (spec.page) {
            var hidden = clips.filter(function (c) { return named[c.id] !== true; });
            if (hidden.length === 0) return clips.length;
            css = hidden.map(function (c) { return quote(c.id) + ', ' + quote(c.id) + ' *'; }).join(', ') + ' { visibility: hidden !important; }';
          } else {
            var shown = clips.filter(function (c) { return named[c.id] === true; });
            var except = shown.map(function (c) { var q = quote(c.id); return ':not(' + q + '):not(' + q + ' *)'; }).join('');
            css = 'html, html *' + except + ' { visibility: hidden !important; } html, body { background: transparent !important; }';
            // What the page made of each clip before the style, which is read with the style gone.
            for (var k = 0; k < shown.length; k++) {
              css += ' ' + quote(shown[k].id) + ' { visibility: ' + getComputedStyle(shown[k].element).visibility + ' !important; }';
            }
          }
          var style = document.createElement('style');
          style.id = id;
          style.textContent = css;
          (document.head || document.documentElement).appendChild(style);
          return clips.length;
        })(
        """;

    private const string IsolationStyleScript = IsolationStyleHead + "\n" + FindClipsFunction + "\n" + IsolationStyleBody;

    // Puts a picture at the bottom of the composition, as what is behind its clips, for a render that reads what Beutl drew under it: a canvas
    // that is the first child of the composition's root, fixed to the viewport, and the lowest of the stacking context it is in, so that the
    // clips' blend modes and backdrop filters see it as they see anything painted before them. It is drawn from the picture the host
    // handed over, which is served under a name of the page's origin. A style of the isolation hides what is not a clip, and the canvas
    // keeps its own visibility with an !important of its own, which a style sheet's does not override. It is taken away when the frame is drawn.
    private const string InstallBackdropScript = """
        (async function (pixelWidth, pixelHeight, cssWidth, cssHeight, url) {
          var old = document.getElementById('hf-backdrop');
          if (old) old.remove();
          var response = await fetch(url, { cache: 'no-store' });
          if (!response.ok) throw new Error('The picture behind the clips was not served: ' + response.status);
          var bytes = new Uint8ClampedArray(await response.arrayBuffer());
          if (bytes.length !== pixelWidth * pixelHeight * 4) throw new Error('The picture behind the clips has ' + bytes.length + ' bytes.');
          var canvas = document.createElement('canvas');
          canvas.id = 'hf-backdrop';
          canvas.width = pixelWidth;
          canvas.height = pixelHeight;
          var set = function (name, value) { canvas.style.setProperty(name, value, 'important'); };
          set('position', 'fixed'); set('left', '0'); set('top', '0'); set('right', 'auto'); set('bottom', 'auto');
          set('width', cssWidth + 'px'); set('height', cssHeight + 'px');
          set('margin', '0'); set('padding', '0'); set('border', '0'); set('display', 'block');
          set('max-width', 'none'); set('max-height', 'none'); set('z-index', '-2147483648'); set('pointer-events', 'none');
          set('visibility', 'visible'); set('opacity', '1'); set('transform', 'none'); set('filter', 'none'); set('mix-blend-mode', 'normal');
          canvas.getContext('2d').putImageData(new ImageData(bytes, pixelWidth, pixelHeight), 0, 0);
          var root = document.querySelector('[data-composition-id]') || document.body;
          root.insertBefore(canvas, root.firstChild);
          return true;
        })(
        """;

    private const string RemoveBackdropScript = """
        (function () {
          var old = document.getElementById('hf-backdrop');
          if (old) old.remove();
          return true;
        })()
        """;

    // The ids of the top-level timed clips, in the order of the document.
    private const string ClipIdsHead = """
        (function () {
        """;

    private const string ClipIdsBody = """
          return findClips().map(function (c) { return c.id; });
        })()
        """;

    private const string ClipIdsScript = ClipIdsHead + "\n" + FindClipsFunction + "\n" + ClipIdsBody;

    // What the style of each given clip does to what is behind it, as the page is after its seek: the clip's own mix-blend-mode and
    // backdrop-filter, its opacity (with that of what it is inside), its border box and corner radii, whether it is a backdrop root,
    // whether its box is not the rectangle the browser reports (a turn, a skew, 3D, a clip path or a mask, on it or on what it is inside),
    // and whether anything in it has a mix-blend-mode or a backdrop-filter. Nothing is drawn, and nothing is left changed.
    private const string ClipStylesScript = """
        (function (ids) {
          var none = function (v) { return v === undefined || v === null || v === '' || v === 'none'; };
          var scrollX = window.scrollX || 0;
          var scrollY = window.scrollY || 0;
          var radius = function (value, width, height) {
            var parts = String(value || '0').split(/\s+/);
            var one = function (text, basis) {
              var n = parseFloat(text);
              if (!isFinite(n)) return 0;
              return /%$/.test(text) ? n * basis / 100 : n;
            };
            return [one(parts[0], width), one(parts.length > 1 ? parts[1] : parts[0], height)];
          };
          // Only a translation leaves the box, the radii of its corners and a blur in the pixels of the page. A rotation, a skew, 3D and a
          // scale (of the transform, of the property of that name, and a zoom) leave the box scaled or turned and the rest as it was written.
          var one = function (text) { return Math.abs(parseFloat(text) - 1) < 1e-6; };
          var turned = function (cs) {
            if (!none(cs.rotate) || !none(cs.perspective) || cs.transformStyle === 'preserve-3d') return true;
            if (!none(cs.scale) && !String(cs.scale).split(/\s+/).every(one)) return true;
            if (cs.zoom !== undefined && !one(cs.zoom)) return true;
            if (none(cs.transform)) return false;
            var m = /^matrix\(([^)]*)\)$/.exec(cs.transform);
            if (!m) return true;
            var v = m[1].split(',').map(parseFloat);
            return Math.abs(v[1]) > 1e-6 || Math.abs(v[2]) > 1e-6 || !one(v[0]) || !one(v[3]);
          };
          var out = [];
          for (var i = 0; i < ids.length; i++) {
            var el = document.getElementById(ids[i]);
            if (!el) continue;
            var cs = getComputedStyle(el);
            var r = el.getBoundingClientRect();
            var backdrop = cs.backdropFilter;
            if (none(backdrop)) backdrop = cs.webkitBackdropFilter;
            var radii = [];
            var corners = [cs.borderTopLeftRadius, cs.borderTopRightRadius, cs.borderBottomRightRadius, cs.borderBottomLeftRadius];
            for (var c = 0; c < corners.length; c++) {
              var pair = radius(corners[c], r.width, r.height);
              radii.push(pair[0], pair[1]);
            }
            var opacity = 1;
            var shaped = false;
            for (var up = el; up && up.nodeType === 1; up = up.parentElement) {
              var ucs = up === el ? cs : getComputedStyle(up);
              var o = parseFloat(ucs.opacity);
              if (isFinite(o)) opacity *= o;
              if (turned(ucs)) shaped = true;
              if (up === el && (!none(ucs.clipPath) || !none(ucs.maskImage) || !none(ucs.webkitMaskImage))) shaped = true;
            }
            var will = cs.willChange || '';
            var root = parseFloat(cs.opacity) < 1 || !none(cs.filter) || !none(cs.maskImage) || !none(cs.webkitMaskImage) || !none(cs.clipPath)
              || !none(backdrop) || cs.mixBlendMode !== 'normal' || /opacity|filter|mask|clip-path|backdrop-filter|mix-blend-mode/.test(will);
            var blend = false;
            var deep = false;
            var all = el.getElementsByTagName('*');
            for (var k = 0; k < all.length && !(blend && deep); k++) {
              var d = getComputedStyle(all[k]);
              if (d.mixBlendMode !== 'normal') blend = true;
              if (!none(d.backdropFilter) || !none(d.webkitBackdropFilter)) deep = true;
            }
            out.push({
              id: ids[i], blend: cs.mixBlendMode || 'normal', backdrop: none(backdrop) ? '' : String(backdrop), opacity: opacity,
              box: [r.left + scrollX, r.top + scrollY, r.width, r.height], radii: radii, backdropRoot: root, shaped: shaped,
              descendantBlend: blend, descendantBackdrop: deep
            });
          }
          return out;
        })(
        """;

    // Where the browser lays out some elements of the page, as the page is after its seek: each element's border box and content
    // box, its own transform about its origin, the opacity of it and of what it is inside, and what it or what it is inside does
    // that a position, a size, an opacity and a 2D transform cannot say. Nothing is drawn, and nothing is left changed: the one
    // thing set, the transform of an element to read its box without it, is put back.
    private const string MeasureScript = """
        (function (ids) {
          var scrollX = window.scrollX || 0;
          var scrollY = window.scrollY || 0;
          var num = function (v) { var n = parseFloat(v); return isFinite(n) ? n : 0; };
          var none = function (v) { return v === undefined || v === '' || v === 'none' || v === 'normal'; };
          var transparent = function (v) { return /^(transparent|rgba\(\s*0\s*,\s*0\s*,\s*0\s*,\s*0\s*\))$/.test(v); };
          var set = function (cs, bad, prefix) {
            if (!none(cs.filter)) bad.push(prefix + 'filter');
            if (!none(cs.backdropFilter) && !none(cs.webkitBackdropFilter)) bad.push(prefix + 'backdrop-filter');
            if (!none(cs.clipPath)) bad.push(prefix + 'clip-path');
            if (!none(cs.maskImage) || !none(cs.webkitMaskImage)) bad.push(prefix + 'mask');
            if (cs.mixBlendMode !== 'normal') bad.push(prefix + 'mix-blend-mode');
            if (!none(cs.translate) || !none(cs.rotate) || !none(cs.scale) || !none(cs.perspective)) bad.push(prefix + 'translate, rotate, scale or perspective');
            if (cs.transformStyle === 'preserve-3d') bad.push(prefix + 'transform-style');
          };
          var measure = function (id) {
            var r = { clipId: id, found: false, tag: '', visible: false, box: [], matrix: [1, 0, 0, 1, 0, 0], content: [], objectFit: '',
                      objectPosition: '', opacity: 1, naturalWidth: 0, naturalHeight: 0, unsupported: [] };
            var el = document.getElementById(id);
            if (!el) return r;
            r.found = true;
            r.tag = el.tagName.toLowerCase();
            var cs = getComputedStyle(el);
            var bad = [];
            set(cs, bad, '');
            if (cs.boxShadow !== 'none') bad.push('box-shadow');
            if (cs.outlineStyle !== 'none' && num(cs.outlineWidth) > 0) bad.push('outline');
            if (['TopLeft', 'TopRight', 'BottomRight', 'BottomLeft'].some(function (c) { return num(cs['border' + c + 'Radius']) > 0; })) bad.push('border-radius');
            if (['Top', 'Right', 'Bottom', 'Left'].some(function (s) { return cs['border' + s + 'Style'] !== 'none' && num(cs['border' + s + 'Width']) > 0; })) bad.push('border');
            if (cs.backgroundImage !== 'none' || !transparent(cs.backgroundColor)) bad.push('background');
            var own = cs.transform === 'none' ? new DOMMatrix() : new DOMMatrix(cs.transform);
            if (!own.is2D) bad.push('3D transform');
            var shown = cs.display !== 'none' && cs.visibility === 'visible';
            var opacity = num(cs.opacity);

            // The box where the layout puts it, which is read with the element's own transform taken away.
            var inline = el.style.getPropertyValue('transform');
            var priority = el.style.getPropertyPriority('transform');
            el.style.setProperty('transform', 'none', 'important');
            var rect = el.getBoundingClientRect();
            el.style.removeProperty('transform');
            if (inline) el.style.setProperty('transform', inline, priority);
            var left = rect.left + scrollX, top = rect.top + scrollY;

            for (var a = el.parentElement; a; a = a.parentElement) {
              var ac = getComputedStyle(a);
              if (ac.display === 'none') shown = false;
              opacity *= num(ac.opacity);
              set(ac, bad, 'what it is inside: ');
              if (ac.transform !== 'none') bad.push('what it is inside: transform');
              if (ac.overflowX !== 'visible' || ac.overflowY !== 'visible') {
                // What clips its content with rounded corners cuts an image in a way that a position and a size cannot say.
                if (['TopLeft', 'TopRight', 'BottomRight', 'BottomLeft'].some(function (c) { return num(ac['border' + c + 'Radius']) > 0; })) {
                  bad.push('what it is inside: a rounded clip (overflow with border-radius)');
                }
                var ar = a.getBoundingClientRect();
                var inner = [ar.left + a.clientLeft, ar.top + a.clientTop, a.clientWidth, a.clientHeight];
                if (a === document.documentElement || a === document.body) inner = [0, 0, window.innerWidth, window.innerHeight];
                var eps = 0.5;
                if (rect.left < inner[0] - eps || rect.top < inner[1] - eps || rect.right > inner[0] + inner[2] + eps || rect.bottom > inner[1] + inner[3] + eps) {
                  bad.push('what it is inside cuts it');
                }
              }
            }
            if (left < -0.5 || top < -0.5 || left + rect.width > window.innerWidth + 0.5 || top + rect.height > window.innerHeight + 0.5) bad.push('it is partly outside the page');

            var origin = cs.transformOrigin.split(/\s+/);
            var ox = num(origin[0]), oy = num(origin[1]);
            var total = new DOMMatrix().translate(ox, oy).multiply(own).translate(-ox, -oy);
            var b = new DOMMatrix().translate(left, top).multiply(total);
            var bl = num(cs.borderLeftWidth), bt = num(cs.borderTopWidth), br = num(cs.borderRightWidth), bb = num(cs.borderBottomWidth);
            var pl = num(cs.paddingLeft), pt = num(cs.paddingTop), pr = num(cs.paddingRight), pb = num(cs.paddingBottom);
            r.box = [left, top, rect.width, rect.height];
            r.matrix = [b.a, b.b, b.c, b.d, b.e, b.f];
            r.content = [bl + pl, bt + pt, rect.width - bl - br - pl - pr, rect.height - bt - bb - pt - pb];
            r.objectFit = cs.objectFit;
            r.objectPosition = cs.objectPosition;
            r.opacity = opacity;
            r.visible = shown && opacity > 0 && rect.width > 0 && rect.height > 0;
            r.naturalWidth = el.naturalWidth || el.videoWidth || 0;
            r.naturalHeight = el.naturalHeight || el.videoHeight || 0;
            r.unsupported = bad.filter(function (item, index) { return bad.indexOf(item) === index; });
            return r;
          };
          return ids.map(measure);
        })(
        """;

    // Takes away the peer connection from every document, before its own scripts run: its sockets go to the servers that its
    // own configuration names, past the request filter and the name rule, and nothing that is drawn needs one. It is a script
    // of its own, installed once, that does not depend on anything a page or a caller supplies.
    private const string IsolationScript = """
        (function () {
          ['RTCPeerConnection', 'webkitRTCPeerConnection'].forEach(function (name) {
            try { delete window[name]; } catch (e) { }
          });
        })();
        """;

    // Applies the variables to the elements that bind to them in the markup, as HyperFrames' runtime does: data-var-text sets an
    // element's own text, data-var-src the src of an image, a video or a sound, and each string, number and boolean is a custom property
    // of the root element. A composition inherits it, and with it what the page does to it there, so only one whose own style sets the
    // property, as HyperFrames' editor writes the defaults, is given the value as well. The page's scripts find what is above them bound,
    // since they read it (to split a title into letters, or to measure it), so the values are written while the parser reads and not only
    // when it is done. The document is watched only until it has been read, and a value is written once, so what the page does with it
    // afterwards stays.
    private const string VariableBindingScript = """
        (function () {
          var texts = new WeakSet();
          var sources = new WeakSet();
          var properties = new WeakMap();
          var isScalar = function (value) { return typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean'; };
          // Whether the parser has left the element, so that no more of its own text is to come: the document has been read, or
          // something follows the element or one that holds it.
          var isParsed = function (element) {
            if (document.readyState !== 'loading') return true;
            for (var node = element; node; node = node.parentNode) if (node.nextSibling) return true;
            return false;
          };
          // The element's own text: what its element children hold is theirs.
          var setText = function (element, text) {
            if (element.childElementCount === 0) { element.textContent = text; return; }
            var written = false;
            element.childNodes.forEach(function (node) {
              if (node.nodeType !== 3) return;
              node.nodeValue = written ? '' : text;
              written = true;
            });
            if (!written) element.insertBefore(document.createTextNode(text), element.firstChild);
          };
          var apply = function () {
            var values;
            try { values = window.__hyperframes.getVariables(); } catch (e) { return; }
            var ids = Object.keys(values || {});
            if (ids.length === 0) return;
            [document.documentElement].concat(Array.from(document.querySelectorAll('[data-composition-id]'))).forEach(function (root) {
              var given = properties.get(root);
              if (!given) properties.set(root, given = new Set());
              ids.forEach(function (id) {
                if (given.has(id) || !isScalar(values[id])) return;
                given.add(id);
                if (root !== document.documentElement && root.style.getPropertyValue('--' + id) === '') return;
                root.style.setProperty('--' + id, String(values[id]).replace(/[;{}<>\r\n]/g, ''));
              });
            });
            document.querySelectorAll('img[data-var-src],video[data-var-src],audio[data-var-src],source[data-var-src]').forEach(function (element) {
              var value = values[element.getAttribute('data-var-src').trim()];
              if (sources.has(element) || typeof value !== 'string' || value === '') return;
              sources.add(element);
              if (element.getAttribute('src') !== value) element.setAttribute('src', value);
            });
            document.querySelectorAll('[data-var-text]').forEach(function (element) {
              var value = values[element.getAttribute('data-var-text').trim()];
              if (texts.has(element) || !isScalar(value) || !isParsed(element)) return;
              texts.add(element);
              setText(element, String(value));
            });
          };
          var observer = new MutationObserver(apply);
          observer.observe(document, { childList: true, subtree: true });
          // Before the deferred and module scripts run, which read the elements too.
          document.addEventListener('readystatechange', function () { if (document.readyState === 'interactive') apply(); });
          // For what scripts have made by then: heard on the window, which comes after the listeners of the document.
          window.addEventListener('DOMContentLoaded', function () { apply(); observer.disconnect(); });
        })();
        """;

    // Tells whether the page is as it was at the last time it was asked, without drawing it. A frame of a page is the page's state, which a
    // seek sets, and the browser paints what that state is: so the state is what is watched, and a frame that was drawn for a state stands for
    // every time the state is the same. It is a count that goes up whenever anything that can change a pixel is seen to have changed since the
    // question before: a write that the page's own scripts made to the document (what a MutationObserver sees, leaving out a write that
    // put back what was there), a style sheet that is not what it was or is turned off or has other media, an animation that is not where it
    // was or has other keyframes or another target, a scroll that a script made, a form control that holds another value. Whatever moves
    // without a write, or that is not seen, makes the page one that cannot be told: a canvas, a video, a frame, an animation that runs on
    // its own, a callback of an animation frame that is pending, a font or a picture that is still loading, a shadow tree, a style sheet too
    // big to read each time. The answer is then not stable, and the frame is drawn every time, as it was before. A picture file does not move
    // by itself (see CefHost), and the picture an <img> is given for another time is a write to the document.
    // The worker's own writes (the isolation style, the picture behind the clips) are left out by bracketing them in begin and end.
    private const string ChangeWatchScript = """
        (function () {
          var name = '__beutlChangeWatch';
          if (Object.prototype.hasOwnProperty.call(window, name)) return;
          var epoch = 1;
          var nonce = String(performance.timeOrigin);
          var queue = [];
          var touched = false;
          var opaque = '';
          var previous = null;
          var shadowsLooked = false;
          var dynamicClean = false;
          var observer = null;
          var absorb = function (list) {
            for (var i = 0; i < list.length; i++) queue.push(list[i]);
            // Nobody asked for a long while, and the page wrote a great deal: that it did is all there is to remember.
            if (queue.length > 20000) { queue.length = 0; touched = true; }
          };
          try {
            observer = new MutationObserver(absorb);
            observer.observe(document, { subtree: true, childList: true, attributes: true, attributeOldValue: true, characterData: true, characterDataOldValue: true });
          } catch (e) { opaque = 'no observer'; }

          // A scroll position is not written to the document, so the scripts that set it say so.
          var touch = function () { touched = true; };
          var wrap = function (target, key) {
            var d = Object.getOwnPropertyDescriptor(target, key);
            if (!d) return;
            try {
              if (typeof d.value === 'function') {
                var original = d.value;
                Object.defineProperty(target, key, { value: function () { touch(); return original.apply(this, arguments); }, writable: true, configurable: true, enumerable: d.enumerable });
              } else if (d.set) {
                var setter = d.set;
                Object.defineProperty(target, key, { get: d.get, set: function (v) { touch(); return setter.call(this, v); }, configurable: true, enumerable: d.enumerable });
              }
            } catch (e) { opaque = 'no hook'; }
          };
          ['scrollTop', 'scrollLeft', 'scroll', 'scrollTo', 'scrollBy', 'scrollIntoView'].forEach(function (key) { wrap(Element.prototype, key); });
          ['scroll', 'scrollTo', 'scrollBy'].forEach(function (key) { wrap(window, key); });
          // A shadow tree has its own writes, which the observer of the document does not see.
          var attach = Element.prototype.attachShadow;
          if (typeof attach === 'function') {
            Element.prototype.attachShadow = function () { opaque = 'shadow tree'; return attach.apply(this, arguments); };
          }
          // What a page leaves for the next animation frame is done in the frame that the worker draws, and is not there when it is asked
          // whether the page changed: a seek that stores the time and a loop of frames that puts it in the document, or a seek that leaves its
          // writes to a frame. The question is asked before any frame of the new time, so a page that has a callback of a frame pending cannot
          // be told, whatever it will do with it. The worker's own frames are not the page's: they are asked for without being counted.
          var nativeFrame = window.requestAnimationFrame;
          var nativeCancel = window.cancelAnimationFrame;
          var pendingFrames = new Set();
          if (typeof nativeFrame === 'function') {
            window.requestAnimationFrame = function (callback) {
              var handle = nativeFrame.call(window, function (time) {
                pendingFrames.delete(handle);
                return callback(time);
              });
              pendingFrames.add(handle);
              return handle;
            };
          }
          if (typeof nativeCancel === 'function') {
            window.cancelAnimationFrame = function (handle) {
              pendingFrames.delete(handle);
              return nativeCancel.call(window, handle);
            };
          }
          // The next tick may fall between this probe and the paint even if no tick fell between probes.
          // Browser interval and timeout ids share a pool, so either clear function can cancel an interval.
          var intervals = new Set();
          var setIntervalNative = window.setInterval;
          window.setInterval = function () {
            var id = setIntervalNative.apply(this, arguments);
            intervals.add(id);
            return id;
          };
          var setTimeoutNative = window.setTimeout;
          var timeoutTicks = 0;
          window.setTimeout = function (cb) {
            if (typeof cb === 'function') {
              var args = Array.prototype.slice.call(arguments, 2);
              return setTimeoutNative.call(window, function () {
                timeoutTicks++;
                return cb.apply(this, args);
              }, arguments[1]);
            }
            if (typeof cb === 'string') {
              var code = cb;
              return setTimeoutNative.call(window, function () {
                timeoutTicks++;
                return (0, eval)(code);
              }, arguments[1]);
            }
            return setTimeoutNative.apply(this, arguments);
          };
          ['clearInterval', 'clearTimeout'].forEach(function (key) {
            var clear = window[key];
            window[key] = function (id) {
              var result = clear.apply(this, arguments);
              intervals.delete(id);
              return result;
            };
          });
          // A box that is observed is laid out again after a seek in a callback that runs in the frame, so a page that observes boxes cannot
          // be told either.
          ['ResizeObserver', 'IntersectionObserver'].forEach(function (key) {
            var Native = window[key];
            if (typeof Native !== 'function') return;
            var Watched = function () { opaque = key; return Reflect.construct(Native, arguments, new.target || Watched); };
            Watched.prototype = Native.prototype;
            window[key] = Watched;
          });

          // What the writes since the question before come to: a node that came or went counts, except where one text was taken out and an
          // equal one put in its place (what setting the text of an element to what it has does); and so does a value that is not the one it
          // was, where the value at the start of the writes is the old value of the first record of it. A write to what is not in the
          // document paints nothing; where it is put in, a record of the document says so.
          var replacedByTheSame = function (plan) {
            var gone = plan.removed.filter(function (n) { return plan.added.indexOf(n) < 0; });
            var came = plan.added.filter(function (n) { return plan.removed.indexOf(n) < 0; });
            if (gone.length !== 1 || came.length !== 1 || gone[0].nodeType !== 3 || came[0].nodeType !== 3) return false;
            var from = plan.removedAt[plan.removed.indexOf(gone[0])];
            var to = plan.addedAt[plan.added.indexOf(came[0])];
            return gone[0].data === came[0].data && from.before === to.before && from.after === to.after;
          };
          var written = function (records) {
            var first = new Map();
            var plans = new Map();
            for (var i = 0; i < records.length; i++) {
              var r = records[i];
              if (r.type === 'childList') {
                if (!r.target.isConnected) continue;
                var plan = plans.get(r.target);
                if (!plan) { plan = { removed: [], removedAt: [], added: [], addedAt: [] }; plans.set(r.target, plan); }
                var context = { before: r.previousSibling, after: r.nextSibling };
                for (var a = 0; a < r.removedNodes.length; a++) { plan.removed.push(r.removedNodes[a]); plan.removedAt.push(context); }
                for (var b = 0; b < r.addedNodes.length; b++) { plan.added.push(r.addedNodes[b]); plan.addedAt.push(context); }
                continue;
              }
              if (!r.target.isConnected) continue;
              var list = first.get(r.target);
              if (!list) { list = []; first.set(r.target, list); }
              var key = r.type === 'attributes' ? '@' + (r.attributeNamespace || '') + '|' + r.attributeName : '#';
              var known = false;
              for (var k = 0; k < list.length; k++) if (list[k].key === key) { known = true; break; }
              if (!known) list.push({ key: key, name: r.attributeName, ns: r.attributeNamespace, old: r.oldValue });
            }
            var changed = false;
            plans.forEach(function (plan) {
              if (!changed && !replacedByTheSame(plan)) changed = true;
            });
            if (changed) return true;
            first.forEach(function (list, target) {
              if (changed) return;
              for (var j = 0; j < list.length; j++) {
                var item = list[j];
                var now = item.key === '#' ? target.data : (item.ns ? target.getAttributeNS(item.ns, item.name) : target.getAttribute(item.name));
                if (now !== item.old) { changed = true; return; }
              }
            });
            return changed;
          };

          var dynamic = 'canvas,video,audio,iframe,frame,object,embed,marquee,animate,animateTransform,animateMotion,set';
          var cssAnimation = typeof CSSAnimation === 'function' ? CSSAnimation : null;
          var cssTransition = typeof CSSTransition === 'function' ? CSSTransition : null;
          var importRule = typeof CSSImportRule === 'function' ? CSSImportRule : null;
          // A number for each element an animation has, so that a target that moves is a change.
          var targets = new WeakMap();
          var targetCount = 0;
          var idOf = function (node) {
            if (!node) return 0;
            var id = targets.get(node);
            if (!id) { id = ++targetCount; targets.set(node, id); }
            return id;
          };

          var hash = function (h, text) {
            for (var i = 0; i < text.length; i++) h = Math.imul(h ^ text.charCodeAt(i), 16777619) >>> 0;
            return h;
          };

          // Why the page cannot be told, or an empty string; and what the state is that is read: where the animations are and what they do
          // there, what the style sheets say and whether they are on, what the form controls hold.
          var look = function () {
            if (opaque) return { why: opaque };
            if (!shadowsLooked) {
              shadowsLooked = true;
              var all = document.getElementsByTagName('*');
              for (var a = 0; a < all.length; a++) if (all[a].shadowRoot) { opaque = 'shadow tree'; return { why: opaque }; }
            }
            if (intervals.size > 0) return { why: 'the page has a running interval' };
            if (pendingFrames.size > 0) return { why: 'an animation frame of the page is pending' };
            if (document.fonts && document.fonts.status !== 'loaded') return { why: 'fonts' };
            var images = document.images;
            for (var i = 0; i < images.length; i++) {
              if (!images[i].complete) return { why: 'picture' };
            }
            if (!dynamicClean) {
              if (document.querySelector(dynamic)) return { why: 'dynamic element' };
              dynamicClean = true;
            }
            var h = 2166136261;
            var animations = document.getAnimations ? document.getAnimations() : [];
            var scripted = 0;
            for (var n = 0; n < animations.length; n++) {
              var animation = animations[n];
              if (animation.playState === 'running' || animation.playState === 'pending') return { why: 'animation' };
              var effect = animation.effect;
              var timing = null;
              try { timing = effect && effect.getComputedTiming ? effect.getComputedTiming() : null; } catch (e) { }
              h = hash(h, timing ? timing.phase + ':' + timing.progress + ':' + timing.currentIteration : 'time:' + animation.currentTime);
              if (effect) {
                // Where an animation is does not say what it does there: its target and its keyframes are state too, and a script can replace
                // either while the progress stays.
                h = hash(h, idOf(effect.target) + '|' + (effect.pseudoElement || '') + '|' + effect.composite + '|' + effect.iterationComposite);
                var ofStyle = (cssAnimation && animation instanceof cssAnimation) || (cssTransition && animation instanceof cssTransition);
                if (!ofStyle) {
                  // The keyframes of a style sheet are read with the sheet; those of a script are read here, and a page with many is not told.
                  if (++scripted > 64) return { why: 'animations' };
                  try { h = hash(h, JSON.stringify(effect.getKeyframes()) + JSON.stringify(effect.getTiming())); } catch (e) { return { why: 'animation' }; }
                }
              }
            }
            var sheets = [];
            for (var s = 0; s < document.styleSheets.length; s++) sheets.push(document.styleSheets[s]);
            var adopted = document.adoptedStyleSheets || [];
            for (var d = 0; d < adopted.length; d++) sheets.push(adopted[d]);
            var count = 0;
            var untold = '';
            var onOf = function (sheet) { return (sheet.disabled ? 'off' : 'on') + '|' + (sheet.media ? sheet.media.mediaText : ''); };
            var scan = function (rules, depth) {
              for (var u = 0; u < rules.length; u++) {
                var rule = rules[u];
                h = hash(h, rule.cssText);
                if (++count > 4000) { untold = 'style sheet'; return; }
                // A sheet that a rule imports is not one of the document's, and what it says is part of the page; one that is not there
                // yet, or cannot be, is not read.
                if (importRule && rule instanceof importRule) {
                  var inner = rule.styleSheet;
                  if (!inner || depth >= 4) { untold = 'style sheet'; return; }
                  h = hash(h, onOf(inner));
                  var innerRules = null;
                  try { innerRules = inner.cssRules; } catch (e) { continue; }
                  if (innerRules) { scan(innerRules, depth + 1); if (untold) return; }
                }
              }
            };
            for (var t = 0; t < sheets.length; t++) {
              // The style that hides the clips that are not drawn is the worker's, and says what is drawn, which the question is about
              // for each part of the page apart: it is not the state of the page.
              if (sheets[t].ownerNode && sheets[t].ownerNode.id === 'hf-clip-isolation') continue;
              // A sheet that a script turns off, or whose media it changes, has the same rules and the same nodes.
              h = hash(h, onOf(sheets[t]));
              var rules = null;
              try { rules = sheets[t].cssRules; } catch (e) { continue; }
              if (!rules) continue;
              scan(rules, 0);
              if (untold) return { why: untold };
            }
            h = hash(h, String(document.fonts ? document.fonts.size : 0));
            var controls = document.querySelectorAll('input,textarea,select');
            for (var c = 0; c < controls.length; c++) {
              var control = controls[c];
              h = hash(h, control.value + '|' + control.checked + '|' + control.selectedIndex);
            }
            return { why: '', state: h + ':' + count };
          };

          var api = {
            // The animation frame of the worker, which is not the page's: it is not told to the page.
            frame: function (callback) { return nativeFrame.call(window, callback); },
            // Count of page timeout callbacks that have executed, so query-seek reuse invalidates even if a timeout only mutates JS state.
            timeoutTicks: function () { return timeoutTicks; },
            // The writes of the page that are waiting are the page's, and are kept; what the worker writes next is not.
            begin: function () { if (observer) absorb(observer.takeRecords()); },
            end: function () { if (observer) observer.takeRecords(); },
            probe: function () {
              if (observer) absorb(observer.takeRecords());
              var records = queue;
              queue = [];
              if (records.length > 0 || touched || previous === null) dynamicClean = false;
              var seen = look();
              var cause = touched ? 'a script scrolled'
                : previous === null ? 'first question'
                : written(records) ? 'a write to the document'
                : seen.why !== '' ? 'cannot be told'
                : seen.state !== previous ? 'a style sheet, an animation, a control or the fonts'
                : '';
              touched = false;
              previous = seen.why === '' ? seen.state : null;
              if (cause !== '') epoch++;
              return { doc: nonce, epoch: epoch, stable: seen.why === '', why: seen.why, cause: cause };
            }
          };
          Object.defineProperty(window, name, { value: api, writable: false, configurable: false, enumerable: false });
        })();
        """;

    // Brackets the worker's own writes to the document, so that they are not taken for the page's.
    private const string WatchBegin = "(function () { var w = window.__beutlChangeWatch; if (w) w.begin(); try { return (";

    private const string WatchEnd = "); } finally { if (w) w.end(); } })()";

    private const string ProbeScript = "(function () { var w = window.__beutlChangeWatch; return w ? w.probe() : null; })()";


    private static readonly bool s_trace = Environment.GetEnvironmentVariable("BEUTL_CEF_TRACE") == "1";

    // BEUTL_HTML_REUSE=0 turns off what lets a frame that the page would draw again stand for the one before it: the page is then drawn
    // every time, as it was before.
    private static readonly bool s_watchChanges = Environment.GetEnvironmentVariable("BEUTL_HTML_REUSE") != "0";

    // The parts of a page that have a frame to compare with; more than this are the pages of an editor that asks for many different ones.
    private const int MaxPaintRecords = 32;

    // BEUTL_CEF_CHECK_REFS=1 makes a closing page wait until CEF has let go of its browser, and write whether it did. A reference that
    // a callback received and did not release keeps the browser for good, so this is how the tests tell that none was left.
    private static readonly bool s_checkReferences = Environment.GetEnvironmentVariable("BEUTL_CEF_CHECK_REFS") == "1";

    // BEUTL_CEF_TEST_DROP_REFRESHES=<n> makes the frames that answer the first n requests for the browser's frame of each render be
    // ignored, as CEF sends none when it drops a request; the tests use it to tell how the worker waits again.
    private static readonly int s_dropRefreshes =
        int.TryParse(Environment.GetEnvironmentVariable("BEUTL_CEF_TEST_DROP_REFRESHES"), out int drops) && drops > 0 ? drops : 0;

    private static readonly Stopwatch s_clock = Stopwatch.StartNew();
    private readonly PageOptions _options;
    private readonly PageFiles _files;
    private readonly PageClient _client;
    private readonly DevToolsObserver _observer;
    private readonly Dictionary<int, TaskCompletionSource<JsonDocument>> _pending = [];
    private readonly PageWarnings _warnings = new();
    private unsafe cef_browser_t* _browser;
    private unsafe cef_browser_host_t* _host;
    private unsafe cef_registration_t* _registration;
    private int _messageId;
    private TaskCompletionSource? _created;
    private TaskCompletionSource? _closed;
    private TaskCompletionSource<bool>? _load;
    private TaskCompletionSource? _paint;
    private nint _target;
    private int _targetCapacity;
    private int _paintedWidth;
    private int _paintedHeight;
    // The frame the last paint left in a texture of the GPU instead of in the target; null when it is in the target.
    private SharedTextureFrame? _exported;
    private bool _requirePixels;
    // Set when making a texture failed once: the browser still draws on the GPU, and its frames are read into memory from then on.
    private bool _sharedTexturesFailed;
    private ISharedTextureExporter? _exporter;
    private string? _sharedTextureNote;
    private string? _loadedVariablesJson;
    private bool _isolationApplied;
    // The page state left by an immediately preceding QueryAsync, so a RenderAsync at the exact same time and variables
    // can skip a duplicate seek while replaying any warnings that seek reported.
    private QuerySeekState? _lastQuerySeek;
    // What the page was when each part of it was last drawn: the frame's stamp, and the state that the watch of the document gave then.
    private readonly Dictionary<string, PaintRecord> _paints = [];
    private long _nextStamp;
    private string? _bootstrapId;
    private string? _fault;
    private bool _closing;
    // While positive, frames that come are ignored, as CEF sends none when it drops a request for the frame (see s_dropRefreshes).
    private int _testDropPaints;

    private readonly record struct PaintRecord(long Stamp, string Doc, long Epoch);

    private readonly record struct WatchState(string Doc, long Epoch, bool Stable);

    private sealed record QuerySeekState(double Time, string Variables, double? Duration, string[] Warnings, WatchState Watch, long TimeoutTicks);

    public PageSession(PageOptions options)
    {
        _options = options;
