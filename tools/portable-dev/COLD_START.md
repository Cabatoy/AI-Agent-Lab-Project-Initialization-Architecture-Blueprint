# Soğuk başlangıç devir denemesi

Bu araç, otomatik yazma açılmadan önce sağlayıcıdan bağımsız geliştirme devrini sentetik kayıtlarda doğrular. Ağ çağrısı yapmaz, ürün çalışma zamanını başlatmaz ve bir zamanlayıcı kurmaz. Sonuç bir kabul iddiası değil, izole bir deneme kaydıdır.

# Cold-start handover mock

## Yönetici özeti

Issue #243, sohbet geçmişi olmayan bir ajanın depoyu güvenli biçimde devralabilmesini ister. Açık taslak #245 bu devir için beş kabul satırı tanımlar ve denemeyi sonraya bırakır. Bu dizin o denemeyi çalıştırır: salt okunur plan, mevcut taslak PR, kayıp yazma yanıtı, eski head doğrulaması ve doğrulanamayan kapasite veya dal kuralları.

Deneme GitHub'a bağlanmaz. Ürün AgentBridge, Control Plane ve Worker sınırları değişmez. #248 (`p0/shared-coordination-service`, `7f96abaa87da31f6b1fb479c5b2bea993dd1f8e0`) #247'yi merge commit ile içerir. O dalda çevrimdışı koordinasyon testleri ve ayrılmış PostgreSQL entegrasyon testleri geçmiştir. Bu mock o servisi çağırmaz; GitHub'a yazma kararı burada kalır ve canlı bir paylaşılan claim deposu çalıştırılmaz. #243 kapısı ve sahip onayı ayrıdır.

## Technical appendix

`cold_start_mock.py` evaluates an in-memory snapshot and returns a JSON decision. The adapter id is `hic.portable-dev.cold-start-mock/v1`. `mergeAllowed`, `priorVerificationUsable`, `outboundEnabled` and `automatedWritesEnabled` stay false. Create, branch and assignment methods increment a counter and then refuse.

| Fixture | Action |
| --- | --- |
| Unassigned issue, no branch, no open PR, read-only | `plan_missing_write` |
| Draft PR without explicit resume permission | `skip_duplicate_pr` |
| Draft PR with explicit resume permission | `resume_existing_pr` |
| Lost create response and a matching PR on reread | `record_existing_pr` |
| Handover head differs from the current PR head | `discard_stale_verification` |
| Agent capacity or branch rules are unknown | `defer_unconfirmed` |

Unknown capacity or branch rules is checked before any pull-request action. A lost create response never issues a second create. A changed head discards the previous verification even when resume permission is present. Claim labels and branch names are not copied into the decision. The repository context helper reports whether canonical files and two approval-gate sentences are present; it does not copy source text into the report.

Run the fixtures:

```bash
python3 -m unittest tests/portable_dev_cold_start_tests.py
python3 tools/portable-dev/cold_start_mock.py <tested-commit-sha>
```

The tested commit is the commit under inspection. It is recorded in the report and is not fetched from a remote.

## Unverified

Live GitHub issue and PR state, branch protection, provider credentials, and a second independent agent process are not exercised here. The mock also does not call the shared coordination service, so it is not evidence that a live shared claim store is running. #248's isolated service and its own tests remain a separate result. #243 and the owner's portability approval stay open.
