// Every action has one name across keyboard, pointer and assistive technology.
const paths={
  add:'M12 5v14M5 12h14',
  close:'m6 6 12 12M18 6 6 18',
  save:'m4 12 5 5L20 6',
  edit:'m14 6 4 4M4 20l4.5-1L20 7.5a2 2 0 0 0 0-3L19 3.5a2 2 0 0 0-3 0L5 14.5Z',
  trash:'M4 6h16M9 6V3h6v3M6 6l1 15h10l1-15M10 10v7m4-7v7',
  calendar:'M3 5h18v16H3ZM3 10h18M8 3v4m8-4v4M12 13v5m-2.5-2.5h5',
  back:'M20 12H4m7-7-7 7 7 7',
  left:'m15 5-7 7 7 7',right:'m9 5 7 7-7 7',
  link:'m10 14 4-4m-5-2 3-3a5 5 0 1 1 7 7l-3 3m-1 1-3 3a5 5 0 1 1-7-7l3-3',
  picture:'M3 4h18v16H3ZM4 17l5-5 3 3 3-4 6 7M9 8a1 1 0 1 1-2 0 1 1 0 1 1 2 0',
  star:'m12 3 2.8 5.8 6.2.9-4.5 4.4 1.1 6.3L12 17.5 6.4 20.4l1.1-6.3L3 9.7l6.2-.9Z',
  join:'M14 20a6 6 0 0 0-12 0m6-9a4 4 0 1 0 0-8 4 4 0 1 0 0 8M19 8v6m-3-3h6',
  leave:'M14 20a6 6 0 0 0-12 0m6-9a4 4 0 1 0 0-8 4 4 0 1 0 0 8m8 0h6',
  users:'M14 20a6 6 0 0 0-12 0m6-9a4 4 0 1 0 0-8 4 4 0 1 0 0 8M16 4a4 4 0 0 1 0 7m1 3a6 6 0 0 1 5 6',
  lock:'M5 10h14v11H5ZM8 10V7a4 4 0 0 1 8 0v3m-4 4v3',
  unlock:'M5 10h14v11H5ZM8 10V7a4 4 0 0 1 8 0m-4 7v3',
  move:'M12 3v18M3 12h18M9 6l3-3 3 3m-6 12 3 3 3-3M6 9l-3 3 3 3m12-6 3 3-3 3',
  pin:'M19 10q0 5-7 12-7-7-7-12a7 7 0 0 1 14 0Zm-4 0a3 3 0 1 1-6 0 3 3 0 1 1 6 0',
  map:'m3 6 6-3 6 3 6-3v15l-6 3-6-3-6 3Zm6-3v15m6-12v15',
  text:'M5 3h10l4 4v14H5ZM9 9h3m-3 4h6m-6 4h5',
  undo:'m8 5-5 5 5 5M4 10h10a6 6 0 0 1 6 6v3',
  view:'M2 12s4-7 10-7 10 7 10 7-4 7-10 7S2 12 2 12Zm13 0a3 3 0 1 1-6 0 3 3 0 1 1 6 0',
  hidden:'m3 3 18 18M9 5.5q7-2 13 6.5l-2 3M5 8q-2 2-3 4s4 7 10 7q2 0 4-1m-7-7q-1 5 5 4',
  command:'m3 7 5 4 4-7 4 7 5-4-2 11H5Zm3 14h12',
  line:'M3 16h4v4H3ZM17 4h4v4h-4ZM7 16 17 8',
  area:'M3 6 9 3l12 6-3 12L3 18Z',
  refresh:'M20 10a8 8 0 1 0-1.5 7M20 4v6h-6',
  help:'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0Zm-12-2a3 3 0 1 1 4 3q-1 .5-1 2m0 2v.1',
  search:'M17 10a7 7 0 1 1-14 0 7 7 0 1 1 14 0Zm-2 5 6 6',
  flag:'M5 21V4c5-4 9 4 15 0v10c-6 4-10-4-15 0',
  menu:'M3 5h18M3 12h18M3 19h18',
  layers:'m2 7 10-5 10 5-10 5ZM2 12l10 5 10-5M2 17l10 5 10-5',
  activity:'M2 12h5l3-8 4 16 3-8h5',
  info:'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0ZM12 11v5m0-9v.3',
  video:'M3 5h12v14H3ZM15 10l6-4v12l-6-4',
  download:'M12 3v12m-5-5 5 5 5-5M3 16v5h18v-5',
  fit:'M3 9V3h6m6 0h6v6m0 6v6h-6m-6 0H3v-6M16 12a4 4 0 1 1-8 0 4 4 0 1 1 8 0Z',
  minus:'M5 12h14',
  down:'m5 9 7 7 7-7',
  target:'M20 12a8 8 0 1 1-16 0 8 8 0 1 1 16 0ZM2 12h5m10 0h5M12 2v5m0 10v5',
  previous:'M5 5v14M19 5 8 12l11 7Z',
  next:'M19 5v14M5 5l11 7-11 7Z',
  rewind:'M4 3v5h5M4 8a9 9 0 1 1-1 8m11-7h-4v3h2a2 2 0 0 1 0 4h-2',
  forward:'M20 3v5h-5m5 0a9 9 0 1 0 1 8m-7-7h-4v3h2a2 2 0 0 1 0 4h-2',
  report:'M4 3v18h17M9 16v-4m5 4V6m5 10V9',
  car:'M3 16v-5l3-6h12l3 6v5H3Zm0-5h18M5 16v3m14-3v3M7 13.5h1m8 0h1',
  impact:'m13 2-9 12h7l-1 8 10-13h-8Z',
  blast:'m12 2 2 6 7-3-3 7 4 5-7-1-3 6-3-6-7 1 4-5-3-7 7 3Z',
};
export function glyph(name) {
  const svg=document.createElementNS('http://www.w3.org/2000/svg','svg');
  svg.setAttribute('viewBox','0 0 24 24');
  svg.setAttribute('aria-hidden','true');
  const shape=document.createElementNS(svg.namespaceURI,'path');
  shape.setAttribute('d',paths[name]);
  svg.append(shape);
  return svg;
}
export function icon(el,name,label=el.getAttribute('aria-label')||el.textContent.trim()) {
  el.setAttribute('aria-label',label);
  el.title=label;
  el.dataset.icon=name;
  el.classList.add('event-icon');
  el.replaceChildren(glyph(name));
  return el;
}
export function action(name,label,callback) {
  const el=icon(document.createElement('button'),name,label);
  el.type='button';
  el.onclick=callback;
  return el;
}
export function hydrate(root=document) {
  for(const el of root.querySelectorAll('[data-icon]:not(.event-icon)')) icon(el,el.dataset.icon);
}
export const photoUrl=(photo,preview=false)=>'/api/events/photos/'+photo.id+(preview?'?preview=true':'');
