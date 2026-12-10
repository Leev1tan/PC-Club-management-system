import registry from './styles.json';

// Runs in <head> before the first paint (app/layout.tsx): sets <html data-theme data-mode> and the owner accent from the
// copy that app/theme.tsx keeps in localStorage, so a page load never shows another style first. The admin UI uses the
// staff member's own style (ccms.style) and mode (ccms.mode); a new style has one mode. The public booking page /book
// always shows the club style in its default mode; the player page /player shows the club style.
// Keep it small and without dependencies: it is inlined as text. The lists come from app/styles.json.
const ids = [...Object.keys(registry.themes), ...Object.keys(registry.styles)];
const defaults = Object.fromEntries([...Object.entries(registry.themes), ...Object.entries(registry.styles)].map(([id, v]) => [id, v.mode]));
const fixed = Object.fromEntries(Object.entries(registry.styles).map(([id, v]) => [id, v.mode]));

export const themeBootScript = `(function(){try{
var d=document.documentElement,T=${JSON.stringify(ids)},D=${JSON.stringify(defaults)},F=${JSON.stringify(fixed)};
var v=JSON.parse(localStorage.getItem('ccms.theme')||'null')||{};
var c=T.indexOf(v.theme)>=0?v.theme:'cyber',p=location.pathname;
var s=/^\\/(book|player)(\\/|\\.html)?$/.test(p)?null:localStorage.getItem('ccms.style');
var t=T.indexOf(s)>=0?s:c;
var m=F[t]||(/^\\/book(\\/|\\.html)?$/.test(p)?null:localStorage.getItem('ccms.mode'));
if(m!=='dark'&&m!=='light')m=D[t];
d.setAttribute('data-theme',t);d.setAttribute('data-mode',m);
var x=t===c&&v.vars&&v.vars[t+':'+m];
if(x&&/^#[0-9A-Fa-f]{6}$/.test(v.accent||''))for(var k in x)if(/^--accent(-contrast|-text)?$/.test(k)&&/^#[0-9A-Fa-f]{6}$/.test(x[k]))d.style.setProperty(k,x[k]);
}catch(e){}})();`;
