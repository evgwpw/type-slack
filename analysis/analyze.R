# Проверка заранее записанного критерия (README, критерий успеха и поправка 1).
#
# Модель (отрицательная биномиальная, по каждому продукту отдельно):
#   fixes ~ shape_bits + log1p(il_bytes) + log1p(other_prs) + log1p(age) + offset(log(window_days))
# где:
#   fixes       — число PR-исправлений, затронувших тип в релизном окне;
#   shape_bits  — основной показатель (поправка 1);
#   il_bytes    — размер типа (байты IL);
#   other_prs   — churn: PR, затронувшие тип в окне, кроме исправлений;
#   age         — номер окна, в котором тип наблюдается, считая от первого появления типа (1, 2, …);
#   window_days — длина окна (экспозиция).
# Число авторов в данных отсутствует — отклонение от плана, указывается в отчёте.
# Стандартные ошибки — кластерно-устойчивые по типу (тип повторяется в окнах).
#
# Критерий:
#   1. exp(b_shape) > 1.2 и 95%-интервал не включает 1 — хотя бы в одном продукте;
#   2. модель с shape_bits лучше предсказывает последнее окно (обучение на остальных; лог-правдоподобие на отложенном окне);
#   3. знак b_shape совпадает в обоих продуктах.

suppressPackageStartupMessages({ library(MASS); library(sandwich); library(lmtest) })

fit_product <- function(path) {
  d <- read.csv(path, stringsAsFactors = FALSE)
  d$version_order <- as.integer(factor(d$version, levels = unique(d$version[order(as.Date(d$window_from))])))
  first <- aggregate(version_order ~ type, d, min)
  names(first)[2] <- "first_order"
  d <- merge(d, first, by = "type")
  d$age <- d$version_order - d$first_order + 1
  d$other_prs <- pmax(d$prs - d$fixes, 0)
  d <- d[order(d$version_order, d$type), ]

  f_full <- fixes ~ shape_bits + log1p(il_bytes) + log1p(other_prs) + log1p(age) + offset(log(window_days))
  f_base <- fixes ~ log1p(il_bytes) + log1p(other_prs) + log1p(age) + offset(log(window_days))

  m <- glm.nb(f_full, data = d)
  vc <- vcovCL(m, cluster = ~type)
  ct <- coeftest(m, vcov. = vc)
  b <- ct["shape_bits", "Estimate"]; se <- ct["shape_bits", "Std. Error"]
  est <- c(irr = exp(b), lo = exp(b - 1.96 * se), hi = exp(b + 1.96 * se), p = ct["shape_bits", "Pr(>|z|)"])

  # Отложенное последнее окно
  last <- max(d$version_order)
  train <- d[d$version_order < last, ]; test <- d[d$version_order == last, ]
  ll <- function(f) {
    mm <- glm.nb(f, data = train)
    mu <- predict(mm, newdata = test, type = "response")
    sum(dnbinom(test$fixes, size = mm$theta, mu = mu, log = TRUE))
  }
  holdout <- c(ll_full = ll(f_full), ll_base = ll(f_base))

  list(name = basename(path), n = nrow(d), types = length(unique(d$type)), windows = last,
       fixes = sum(d$fixes), with_flags = mean(d$shape_bits > 0), coef = ct, est = est, holdout = holdout)
}

files <- c("data/obs-efcore.csv", "data/obs-jellyfin.csv")
res <- lapply(files, fit_product)

out <- c()
say <- function(...) { line <- paste0(...); cat(line, "\n"); out <<- c(out, line) }
for (r in res) {
  say("## ", r$name)
  say("наблюдений ", r$n, ", типов ", r$types, ", окон ", r$windows, ", исправлений-касаний ", r$fixes,
      ", доля наблюдений с флагами ", sprintf("%.1f%%", 100 * r$with_flags))
  say("```"); out <- c(out, capture.output(print(r$coef))); print(r$coef); say("```")
  say(sprintf("shape_bits: exp(b) = %.3f, 95%% ДИ [%.3f; %.3f], p = %.4f", r$est["irr"], r$est["lo"], r$est["hi"], r$est["p"]))
  say(sprintf("отложенное окно: лог-правдоподобие с shape_bits %.2f, без %.2f", r$holdout["ll_full"], r$holdout["ll_base"]))
  say("")
}
c1 <- any(sapply(res, function(r) r$est["irr"] > 1.2 && r$est["lo"] > 1))
c2 <- all(sapply(res, function(r) r$holdout["ll_full"] > r$holdout["ll_base"]))
c3 <- length(unique(sapply(res, function(r) sign(log(r$est["irr"]))))) == 1
say("## Критерий")
say("1. exp(b) > 1.2 и ДИ не включает 1 хотя бы в одном продукте: ", ifelse(c1, "выполнен", "не выполнен"))
say("2. модель с shape_bits лучше на отложенном окне (в обоих продуктах): ", ifelse(c2, "выполнен", "не выполнен"))
say("3. знак совпадает в обоих продуктах: ", ifelse(c3, "выполнен", "не выполнен"))
say("Итог: ", ifelse(c1 && c2 && c3, "ГИПОТЕЗА ПОДТВЕРЖДЕНА по заранее записанному критерию", "гипотеза НЕ подтверждена по заранее записанному критерию"))
writeLines(out, "results.md")
