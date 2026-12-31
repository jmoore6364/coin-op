import { Component, input } from '@angular/core';
import { FormArray, FormBuilder, FormControl, FormGroup, ReactiveFormsModule } from '@angular/forms';
import type { BillingKind } from '../../api/models/billing-kind';
import {
  BILLING_KINDS,
  CADENCE_LABEL,
  CADENCES,
  type InvoiceCadence,
  KIND_LABEL,
  PERIOD_LABEL,
  RETAINER_PERIODS,
  type RetainerPeriod,
  type TermsInput,
} from './worlds';

export type MilestoneGroup = FormGroup<{ name: FormControl<string>; amount: FormControl<string>; dueDate: FormControl<string> }>;

export type TermsGroup = FormGroup<{
  kind: FormControl<BillingKind>;
  amount: FormControl<string>;
  every: FormControl<RetainerPeriod>;
  dueDay: FormControl<string>;
  rate: FormControl<string>;
  cadence: FormControl<InvoiceCadence>;
  expectedHours: FormControl<string>;
  milestones: FormArray<MilestoneGroup>;
}>;

function milestoneGroup(fb: FormBuilder, m = { name: '', amount: '', dueDate: '' }): MilestoneGroup {
  return fb.nonNullable.group({ name: m.name, amount: m.amount, dueDate: m.dueDate });
}

/** A form group for billing terms, filled in from `v`. Read it back with getRawValue(), which is a TermsInput. */
export function termsGroup(fb: FormBuilder, v: TermsInput): TermsGroup {
  return fb.nonNullable.group({
    kind: v.kind,
    amount: v.amount,
    every: v.every,
    dueDay: v.dueDay,
    rate: v.rate,
    cadence: v.cadence,
    expectedHours: v.expectedHours,
    milestones: fb.array(v.milestones.map((m) => milestoneGroup(fb, m))),
  });
}

/** Worlds (#38): edits billing terms: a retainer, an hourly rate, or a list of milestones. */
@Component({
  selector: 'co-terms-editor',
  imports: [ReactiveFormsModule],
  template: `
    <fieldset class="grid gap-3 sm:grid-cols-3 border-0 p-0 m-0" [formGroup]="group()">
      <legend class="sr-only">Billing terms</legend>
      <label class="field">
        <span>Bills by</span>
        <select formControlName="kind" (change)="kindChanged()">
          @for (k of kinds; track k) { <option [value]="k">{{ kindLabel[k] }}</option> }
        </select>
      </label>
      @switch (group().controls.kind.value) {
        @case ('Retainer') {
          <label class="field">
            <span>Amount ($)</span>
            <input formControlName="amount" inputmode="decimal" autocomplete="off" placeholder="2500.00" />
          </label>
          <label class="field">
            <span>Every</span>
            <select formControlName="every">
              @for (p of periods; track p) { <option [value]="p">{{ periodLabel[p] }}</option> }
            </select>
          </label>
          <label class="field">
            <span>Due day of the month</span>
            <input formControlName="dueDay" inputmode="numeric" autocomplete="off" />
          </label>
        }
        @case ('Hourly') {
          <label class="field">
            <span>Rate per hour ($)</span>
            <input formControlName="rate" inputmode="decimal" autocomplete="off" placeholder="150.00" />
          </label>
          <label class="field">
            <span>Invoiced</span>
            <select formControlName="cadence">
              @for (c of cadences; track c) { <option [value]="c">{{ cadenceLabel[c] }}</option> }
            </select>
          </label>
          <label class="field">
            <span>Expected hours each period <small class="text-ink3">(optional)</small></span>
            <input formControlName="expectedHours" inputmode="numeric" autocomplete="off" />
          </label>
        }
        @default {
          <div class="sm:col-span-3 grid gap-2" formArrayName="milestones">
            @for (m of group().controls.milestones.controls; track m; let i = $index) {
              <div class="grid gap-2 sm:grid-cols-[1fr_9rem_10rem_auto] items-end" [formGroupName]="i">
                <label class="field">
                  <span>Milestone {{ i + 1 }} name</span>
                  <input formControlName="name" autocomplete="off" maxlength="80" />
                </label>
                <label class="field">
                  <span>Milestone {{ i + 1 }} amount ($)</span>
                  <input formControlName="amount" inputmode="decimal" autocomplete="off" />
                </label>
                <label class="field">
                  <span>Milestone {{ i + 1 }} due</span>
                  <input type="date" formControlName="dueDate" />
                </label>
                <button type="button" class="btn" (click)="removeMilestone(i)" [attr.aria-label]="'Remove milestone ' + (i + 1)">Remove</button>
              </div>
            }
            <div><button type="button" class="btn" (click)="addMilestone()">+ Milestone</button></div>
          </div>
        }
      }
    </fieldset>
  `,
})
export class TermsEditor {
  readonly group = input.required<TermsGroup>();

  protected readonly kinds = BILLING_KINDS;
  protected readonly periods = RETAINER_PERIODS;
  protected readonly cadences = CADENCES;
  protected readonly kindLabel = KIND_LABEL;
  protected readonly periodLabel = PERIOD_LABEL;
  protected readonly cadenceLabel = CADENCE_LABEL;

  private readonly fb = new FormBuilder();

  /** Milestones start with one row to fill in. */
  protected kindChanged(): void {
    const g = this.group();
    if (g.controls.kind.value === 'Milestone' && g.controls.milestones.length === 0) this.addMilestone();
  }

  protected addMilestone(): void {
    this.group().controls.milestones.push(milestoneGroup(this.fb));
  }

  protected removeMilestone(i: number): void {
    this.group().controls.milestones.removeAt(i);
  }
}
