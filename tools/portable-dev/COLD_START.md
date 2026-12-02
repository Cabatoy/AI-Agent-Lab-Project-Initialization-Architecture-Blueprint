# Soğuk başlangıç devir denemesi

Bu araç, otomatik yazma açılmadan önce sağlayıcıdan bağımsız geliştirme devrini sentetik kayıtlarda doğrular. Ağ çağrısı yapmaz, ürün çalışma zamanını başlatmaz ve bir zamanlayıcı kurmaz. Sonuç bir kabul iddiası değil, izole bir deneme kaydıdır.

# Cold-start handover mock

## Yönetici özeti

Issue #243, sohbet geçmişi olmayan bir ajanın depoyu güvenli biçimde devralabilmesini ister. #245 devir için beş kabul satırı tanımladı ve `main` dalına `9d7aa7d` ile birleşti. Bu dizin denemeyi çalıştırır: salt okunur plan, mevcut taslak PR, kayıp yazma yanıtı, eski head doğrulaması ve doğrulanamayan kapasite veya dal kuralları.

Deneme GitHub'a bağlanmaz. Ürün AgentBridge, Control Plane ve Worker sınırları değişmez. #248'in yerini alan #255 paylaşılan koordinasyon çalışmasını `01152af` ile, #249'un yerini alan #256 ise cold-start denemesini `2b675e0` ile `main` dalına birleştirdi. Koordinasyon için çevrimdışı testler ve ayrılmış PostgreSQL entegrasyon testleri geçmiştir. Bu mock o servisi çağırmaz; canlı bir paylaşılan claim deposu çalıştırıldığını kanıtlamaz. #243 kapısı ve sahip onayı ayrıdır.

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

Live GitHub issue and PR state, branch protection, provider credentials, and a live second-agent handover on GitHub are not exercised here. The mock also does not call the shared coordination service, so it is not evidence that a live shared claim store is running. The coordination work merged via #255 and its tests remain a separate result. As checked on 2 December 2026, #243 remains open; the owner's portability approval is not established by these merges or this mock.
