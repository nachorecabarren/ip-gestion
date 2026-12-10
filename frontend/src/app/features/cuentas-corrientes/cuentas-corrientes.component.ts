import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormBuilder, FormGroup, Validators, ReactiveFormsModule } from '@angular/forms';
import { ApiService } from '../../core/services/api.service';
import { ConfirmService } from '../../shared/services/confirm.service';
import { EntityBalance } from '../../shared/models/models';
import { PaginationComponent, PageParams } from '../../shared/components/pagination/pagination.component';
import { EscapeCloseDirective } from '../../shared/directives/escape-close.directive';
import { AutoFocusDirective } from '../../shared/directives/auto-focus.directive';
import { confirmDiscard } from '../../shared/utils/confirm-discard';

@Component({
  selector: 'app-cuentas-corrientes',
  standalone: true,
  imports: [CommonModule, ReactiveFormsModule, PaginationComponent, EscapeCloseDirective, AutoFocusDirective],
  templateUrl: './cuentas-corrientes.component.html',
  styleUrls: ['./cuentas-corrientes.component.scss']
})
export class CuentasCorrientesComponent implements OnInit {
  private api = inject(ApiService);
  private fb = inject(FormBuilder);
  private confirm = inject(ConfirmService);

  balances = signal<EntityBalance[]>([]);
  total = signal(0);
  page = signal(1);
  pageSize = signal(100);
  loading = signal(true);
  showModal = signal(false);
  tcBlue = signal(0);
  saveError = signal('');
  selectedEntity = signal<EntityBalance | null>(null);
  filterMode = signal('');

  form!: FormGroup;

  ngOnInit() {
    this.initForm();
    this.load();
    this.api.getTcBlue().subscribe(r => this.tcBlue.set(r.rate));
  }

  initForm() {
    this.form = this.fb.group({
      entityId: [''],
      amountUsd: [0, [Validators.required, Validators.min(0.01)]],
      method: ['USD_CASH', Validators.required],
      currency: ['USD'],
      exchangeRateUsd: [1],
      notes: [''],
    });

    // El monto se carga en u$d; si el método es en pesos, la caja registra pesos al TC.
    this.form.get('method')?.valueChanges.subscribe(m => {
      const isArs = ['ARS_CASH', 'ARS_TR', 'MERCADOPAGO'].includes(m);
      this.form.patchValue({ currency: isArs ? 'ARS' : 'USD', exchangeRateUsd: isArs ? this.tcBlue() : 1 }, { emitEvent: false });
    });
  }

  load() {
    this.loading.set(true);
    this.api.getBalances(undefined, this.filterMode() || undefined, this.page(), this.pageSize()).subscribe({
      next: r => { this.balances.set(r.items); this.total.set(r.total); this.loading.set(false); }
    });
  }

  applyFilters() {
    this.page.set(1);
    this.load();
  }

  onPageParams(p: PageParams) {
    this.page.set(p.page);
    this.pageSize.set(p.pageSize);
    this.load();
  }

  openPayment(b: EntityBalance) {
    this.selectedEntity.set(b);
    this.saveError.set('');
    this.form.patchValue({ entityId: b.entityId, amountUsd: Math.abs(b.balanceUsd) });
    this.form.markAsPristine();
    this.showModal.set(true);
  }

  async dismissModal() {
    if (!(await confirmDiscard(this.confirm, this.form))) return;
    this.showModal.set(false);
  }

  submit() {
    if (this.form.invalid) return;
    const v = this.form.value;
    // Sign: if balance > 0 (nos deben), recibimos pago → positivo. Si < 0 (debemos), pagamos → negativo
    const adj = this.selectedEntity()!.balanceUsd > 0 ? -Math.abs(v.amountUsd) : Math.abs(v.amountUsd);
    this.api.recordPayment({ ...v, amountUsd: adj }).subscribe({
      next: () => {
        this.showModal.set(false);
        this.load();
      },
      error: (e) => this.saveError.set(e?.error?.error || e?.error?.title || 'No se pudo registrar el pago.'),
    });
  }

  getBalanceClass(b: number) { return b > 0 ? 'text-green' : b < 0 ? 'text-red' : ''; }
  getBalanceLabel(b: number) { return b > 0 ? 'A cobrar' : b < 0 ? 'A pagar' : 'Al día'; }
  getEntityTypeLabel(t: string) {
    return ({ PROVIDER: 'Proveedor', CLIENT: 'Cliente', TECHNICIAN: 'Técnico', COURIER: 'Mensajería' } as Record<string,string>)[t] ?? t;
  }
}
