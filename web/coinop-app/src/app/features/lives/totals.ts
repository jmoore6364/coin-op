import { EntityResponse } from '../../api/models/entity-response';
import { SubscriptionResponse } from '../../api/models/subscription-response';

export interface EntityMonthlyTotal {
  entity: EntityResponse;
  monthlyCents: number;
}

/**
 * Active monthly cost per entity, in the order the entities are listed. Money never mixes between
 * entities, so there is deliberately no combined figure: the All view shows one total per player.
 */
export function monthlyByEntity(entities: readonly EntityResponse[], subscriptions: readonly SubscriptionResponse[]): EntityMonthlyTotal[] {
  return entities.map((entity) => ({
    entity,
    monthlyCents: subscriptions
      .filter((s) => s.entityId === entity.id && s.status === 'Active')
      .reduce((sum, s) => sum + s.monthlyCostCents, 0),
  }));
}
