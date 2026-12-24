# РАЗВЕДОЧНЫЙ анализ: люфт v2 (достижимые состояния флагов, tools/semantic.cs).
# Не входит в заранее записанный критерий и не меняет его итог (см. README, «Результат»).
# Любой «положительный» результат здесь — повод для новой предрегистрации на других проектах, а не подтверждение.
#
# Модель: та же, что в analyze.R, плюс slack2_bits; только наблюдения, где люфт v2 измерен
# (тип найден семантическим анализом и не помечен capped).

suppressPackageStartupMessages({ library(MASS); library(sandwich); library(lmtest) })

explore <- function(product) {
  d <- read.csv(sprintf("data/obs-%s.csv", product), stringsAsFactors = FALSE)
  s <- read.csv(sprintf("data/semantic-%s.csv", product), stringsAsFactors = FALSE)
  s <- s[s$capped == 0, c("version", "type", "slack2_bits", "domain_bits")]
  d$version_order <- as.integer(factor(d$version, levels = unique(d$version[order(as.Date(d$window_from))])))
  first <- aggregate(version_order ~ type, d, min); names(first)[2] <- "first_order"
  d <- merge(d, first, by = "type")
  d$age <- d$version_order - d$first_order + 1
  d$other_prs <- pmax(d$prs - d$fixes, 0)
  n_all <- nrow(d)
  d <- merge(d, s, by = c("version", "type"))
  out <- c(sprintf("## %s (разведочно)", product),
           sprintf("наблюдений с измеренным люфтом v2: %d из %d; с люфтом v2 > 0: %d; исправлений-касаний в подвыборке: %d",
                   nrow(d), n_all, sum(d$slack2_bits > 0.01), sum(d$fixes)))
  if (sum(d$slack2_bits > 0.01) < 10) return(c(out, "слишком мало наблюдений с люфтом v2 > 0 — модель не строится", ""))
  m <- glm.nb(fixes ~ slack2_bits + shape_bits + log1p(il_bytes) + log1p(other_prs) + log1p(age) + offset(log(window_days)), data = d)
  ct <- coeftest(m, vcov. = vcovCL(m, cluster = ~type))
  b <- ct["slack2_bits", "Estimate"]; se <- ct["slack2_bits", "Std. Error"]
  c(out, "```", capture.output(print(ct)), "```",
    sprintf("slack2_bits: exp(b) = %.3f, 95%% ДИ [%.3f; %.3f], p = %.4f", exp(b), exp(b - 1.96 * se), exp(b + 1.96 * se), ct["slack2_bits", "Pr(>|z|)"]), "")
}

res <- c("# Разведочно: люфт v2", "", unlist(lapply(c("efcore", "jellyfin"), explore)))
writeLines(res); writeLines(res, "explore_v2.md")
