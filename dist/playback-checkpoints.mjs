import { latest, factionKey, actorNameAt } from './playback-model.mjs';

// Use ownership and faction at the event time, not the actor's final state.
export function combatCheckpoints(model) {
  const points = [];
  for (const event of model.deaths) {
    for (const [kind, id] of [['death', event.data.entity], ['kill', event.data.killer]]) {
      if (kind === 'kill' && id === event.data.entity) continue;
      const actor = model.actors.get(id);
      if (!actor) continue;
      const state = actor.states[latest(actor.states, event.timeMs)];
      if (!state?.human) continue;
      points.push({kind, event, id, timeMs:event.timeMs, faction:factionKey(state.data),
        name:actorNameAt(model, actor, event.timeMs)});
    }
  }
  return points;
}
