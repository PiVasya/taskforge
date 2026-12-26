import React, { memo } from 'react';
import { LogIn, LogOut, Skull } from 'lucide-react';

const frames = {
  task: 'Достиженіе',
  goal: 'Цѣль',
  challenge: 'Испытаніе',
};
const clock = new Intl.DateTimeFormat('ru', { hour: '2-digit', minute: '2-digit' });
const calendar = new Intl.DateTimeFormat('ru', { day: 'numeric', month: 'long', year: 'numeric' });

export function ServerMark() {
  return (
    <svg className="mc-mark" viewBox="0 0 48 48" fill="none" aria-hidden="true">
      <path d="M3 16 24 6l21 10v19L24 46 3 35Z" fill="#29252d" stroke="#1b1721" strokeLinejoin="round" strokeWidth="3" />
      <path d="m4 17 20 9v18L4 34Z" fill="#af6f50" />
      <path d="m44 17-20 9v18l20-10Z" fill="#79473e" />
      <path d="m4 16 20-9 20 9-20 10Z" fill="#b5ec84" />
      <path d="m4 16 20 10v8l-5-2v-3l-5-2v4l-5-3v-4l-5-2Z" fill="#6ab970" />
      <path d="M24 26 44 16v8l-6 3v-3l-4 2v5l-5 2v-2l-5 3Z" fill="#39845f" />
      <path d="m9 31 5 2v4l-5-2Zm8 3 4 2v3l-4-2Z" fill="#da9862" />
      <path d="m36 30 5-2v4l-5 2Zm-9 6 4-2v4l-4 2Z" fill="#9c5e49" />
      <path d="m13 16 6-3 5 2-6 3Zm14 4 5-3 4 2-5 2Z" fill="#84d16b" />
      <path d="M24 16V9m0 4h-5v-3m5 1h5V8" stroke="#297653" strokeWidth="3" />
      <path d="M21 1h6v2h2v5h-3v2h-5V8h-2V3h2Z" fill="#f66b77" />
      <path d="M21 3h4v3h-4Z" fill="#ffdf97" />
    </svg>
  );
}

function Medal({ frame }) {
  return (
    <svg viewBox="0 0 24 24" className="mc-medal" shapeRendering="crispEdges" aria-hidden="true">
      <path fill="currentColor" d="M3 2h2v2h2v2H5v2H3V6H1V4h2Zm17 13h1v2h2v1h-2v2h-1v-2h-2v-1h2Z" />
      {frame === 'challenge' ? (
        <>
          <path fill="#623aa8" d="M11 1h2v4h3v3h3v3h3v3h-4v3h-3v3h-2v3h-2v-3H9v-3H6v-3H2v-3h3V8h3V5h3Z" />
          <path fill="#ce95ff" d="M11 3h2v4h2v2h3v2h2v2h-4v2h-2v3h-3v-2H8v-2H6v-2H4v-1h3V9h2V7h2Z" />
          <path fill="#fff1ff" d="M11 6h2v4h3v2h-3v3h-2v-3H8v-2h3Z" />
        </>
      ) : frame === 'goal' ? (
        <>
          <path fill="#b76721" d="M6 4h12v2h4v6h-3v2h-4v2h-2v3h4v3H7v-3h4v-3H9v-2H5v-2H2V7h4Z" />
          <path fill="#ffc149" d="M6 3h12v2h4v6h-3v2h-4v2h-2v3h3v2H8v-2h3v-3H9v-2H5v-2H2V6h4Zm0 5H4v2h2v1h1v-1H6Zm12-1v3h-1v1h1v-1h2V7Z" fillRule="evenodd" />
          <path fill="#fff4b0" d="M7 4h9v2H9v5H7Z" />
        </>
      ) : (
        <>
          <path fill="#17745a" d="M8 3h9v2h2v3h2v8h-2v2h-3v3H8v-2H5v-3H3V9h2V6h3Z" />
          <path fill="#49d6a0" d="M8 3h8v2h2v3h2v6h-3v3h-2v2H9v-2H6v-3H4V9h2V6h2Z" />
          <path fill="#9bf8bd" d="M8 5h8v2h2v6h-3v3H9v-2H7V8h1Z" />
          <path fill="#21a584" d="M10 8h5v5h-5Z" />
          <path fill="#edfff8" d="M8 6h5v2h-3v3H8Z" />
        </>
      )}
    </svg>
  );
}

function dayLabel(day) {
  const today = new Date();
  if (day === today.toDateString()) return 'Сегодня';
  today.setDate(today.getDate() - 1);
  return day === today.toDateString() ? 'Вчера' : calendar.format(new Date(day));
}

function Stamp({ event }) {
  return <time dateTime={event.utc} title={new Date(event.utc).toLocaleString('ru')}>{clock.format(event.at)}</time>;
}

function Notice({ event }) {
  const death = event.kind === 'deaths';
  const enter = event.source === 'MinecraftJoin';
  const Icon = death ? Skull : enter ? LogIn : LogOut;
  const { author, body } = event;
  const named = body.startsWith(author + ' ');
  return (
    <div className={'mc-notice ' + (death ? 'mc-death' : enter ? 'mc-join' : 'mc-leave')}>
      <Icon aria-hidden="true" size={16} />
      <span>{named ? <><b>{author}</b>{body.slice(author.length)}</> : body}</span>
      <Stamp event={event} />
    </div>
  );
}

function Award({ event }) {
  const { award, author, body } = event;
  const frame = Object.hasOwn(frames, award?.frame) ? award.frame : 'task';
  return (
    <div className={'mc-award mc-' + frame}>
      <div className="mc-insignia"><Medal frame={frame} /></div>
      <div className="mc-award-copy">
        <div className="mc-award-meta">
          <span>{frames[frame]}</span>{award?.title && <b>{author}</b>}
          <Stamp event={event} />
        </div>
        <strong>{award?.title || body}</strong>
        {award?.description && <p>{award.description}</p>}
      </div>
    </div>
  );
}

function Message({ event }) {
  const site = event.source === 'SiteAdmin' || event.source === 'SiteUser';
  const initials = Array.from(event.author).slice(0, 2).join('').toUpperCase();
  return (
    <div className={'mc-message ' + (site ? 'mc-site' : 'mc-game')}>
      <span className="mc-avatar" aria-hidden="true">
        {site && event.avatarUrl ? <img src={event.avatarUrl} alt="" loading="lazy" referrerPolicy="no-referrer" /> : initials}
      </span>
      <div className="mc-bubble">
        <div className="mc-byline">
          <b>{event.author}</b><span>{site ? 'TaskForge' : 'Minecraft'}</span>
          <Stamp event={event} />
        </div>
        <p dir="auto">{event.body}</p>
      </div>
    </div>
  );
}

export const MinecraftEvent = memo(function MinecraftEvent({ event, newDay }) {
  return (
    <li>
      {newDay && <div className="mc-day">{dayLabel(event.day)}</div>}
      {event.kind === 'awards' ? <Award event={event} />
        : event.kind === 'messages' ? <Message event={event} /> : <Notice event={event} />}
    </li>
  );
});
