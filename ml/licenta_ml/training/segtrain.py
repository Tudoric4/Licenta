"""Training and prediction of one segmentation network (docs/antrenare.md, "Modelele").

The recipe is the same for every run (cross-validation folds and final model), chosen for
small industrial datasets (a few hundred 512x512 pictures, tiny defects, many more OK pictures
than defective ones). Every constant lives in ``SegmentationRecipe`` with the reason for it.

One run: the network is built (initialisation seeded), trained epoch by epoch with AdamW, a
linear warm-up then a cosine decay defined over ``max_epochs`` (so a run stopped early and the
final run that stops at the learnt epoch follow the same curve), mixed precision on CUDA, and,
when the run has an inner validation part, early stopping on its defect Dice; the weights of
the best epoch are kept. Cancellation is checked at every batch.
"""

from __future__ import annotations

import contextlib
import math
import warnings
from collections.abc import Callable, Iterator, Mapping, Sequence
from dataclasses import dataclass
from typing import Any, Final

import numpy as np
import numpy.typing as npt

from licenta_ml.training.data import (
    IGNORE_INDEX,
    PURPOSE_SEGMENTATION_TRAIN,
    PURPOSE_SEGMENTATION_VALIDATION,
    ImageStore,
    augment,
    normalize,
    to_input,
)

IMAGENET_MEAN: Final = (0.485, 0.456, 0.406)
IMAGENET_STD: Final = (0.229, 0.224, 0.225)


@dataclass(frozen=True, slots=True)
class SegmentationRecipe:
    batch_size: int = 8
    """Measured at 512x512 with fp16: SegFormer 2.25 GiB peak, U-Net++ 3.6 GiB: both fit 8 GB
    with room for the CUDA context and the cached weights of the best epoch."""
    learning_rate: float = 2e-4
    """AdamW peak rate for fine-tuning a pretrained encoder on a few hundred pictures."""
    weight_decay: float = 1e-2
    """AdamW default; mild regularisation for small datasets."""
    warmup_fraction: float = 0.05
    """Linear warm-up over the first 5% of the steps: protects the pretrained weights from the
    large gradients of a fresh decoder head."""
    min_learning_rate_ratio: float = 0.01
    """Cosine decay down to 1% of the peak at ``max_epochs``."""
    dice_weight: float = 1.0
    """Loss = cross-entropy + Dice of the defect channels. Cross-entropy alone is dominated by
    the background on tiny defects; Dice is insensitive to that imbalance."""
    dice_present_only: bool = False
    """Leave a defect class out of the batch Dice mean when no picture of the batch has it.
    For an absent class the Dice term is minimised by driving its probability to zero on
    every pixel; on a small, low-contrast class SegFormer then never recovers (measured on a
    real dataset: the class stayed dead in 4 of 5 runs without this, alive in 5 of 5 with it,
    the other class unchanged). Cross-entropy still penalises false defects on such batches.
    Off for U-Net++, which learns the same class with the plain term and was not measured
    with the other one at the full schedule."""
    patience: int = 10
    """Epochs without improvement of the validation Dice before stopping."""
    min_epochs: int = 10
    """Never stop before this (the first epochs often predict no defect at all)."""
    ok_per_annotated: int = 2
    """An epoch has every annotated defect picture and at most this many OK pictures per
    annotated one (a fresh seeded sample each epoch): balances the classes and keeps the epoch
    length bounded when there are thousands of OK pictures."""
    min_ok_per_epoch: int = 16
    gradient_clip: float = 1.0
    """Clips rare large gradients (a tiny batch full of defects)."""


SEGMENTATION_RECIPES: Final[Mapping[str, SegmentationRecipe]] = {
    "segformer": SegmentationRecipe(batch_size=8, learning_rate=2e-4, dice_present_only=True),
    "unetpp": SegmentationRecipe(batch_size=8, learning_rate=3e-4),
}
DEFAULT_RECIPE: Final = SegmentationRecipe()

PREDICT_BATCH: Final = 8

_IMPROVEMENT: Final = 1e-4
_LOSS_IMPROVEMENT: Final = 1e-3
"""A validation loss lower by at least this than every earlier one counts as "still learning"
and restarts the patience of the early stopping; smaller steps are noise around a minimum."""


@dataclass(frozen=True, slots=True)
class RunData:
    """The images of one run. ``train_ids`` and ``validation_ids`` are OK or annotated defect
    images of the run's own training parts; ``ok_ids`` tells which are OK."""

    train_ids: tuple[int, ...]
    validation_ids: tuple[int, ...]
    ok_ids: frozenset[int]


@dataclass
class RunResult:
    network: Any
    """The trained network on the device, in eval mode, with the weights of ``epochs``."""
    epochs: int
    """Best epoch (early stopping) or the number of epochs trained."""


def learning_rate_factor(step: int, total_steps: int, recipe: SegmentationRecipe) -> float:
    warmup = max(1, int(round(recipe.warmup_fraction * total_steps)))
    if step < warmup:
        return (step + 1) / warmup
    progress = min(1.0, (step - warmup) / max(1, total_steps - warmup))
    floor = recipe.min_learning_rate_ratio
    return floor + (1.0 - floor) * 0.5 * (1.0 + math.cos(math.pi * progress))


def epoch_order(
    data: RunData, recipe: SegmentationRecipe, generator: np.random.Generator
) -> list[int]:
    annotated = [i for i in data.train_ids if i not in data.ok_ids]
    ok = [i for i in data.train_ids if i in data.ok_ids]
    count = min(len(ok), max(recipe.min_ok_per_epoch, recipe.ok_per_annotated * len(annotated)))
    chosen = [ok[i] for i in np.sort(generator.choice(len(ok), size=count, replace=False))] if count else []
    members = annotated + chosen
    return [members[i] for i in generator.permutation(len(members))]


def epoch_length(data: RunData, recipe: SegmentationRecipe) -> int:
    annotated = sum(1 for i in data.train_ids if i not in data.ok_ids)
    ok = len(data.train_ids) - annotated
    return annotated + min(ok, max(recipe.min_ok_per_epoch, recipe.ok_per_annotated * annotated))


def train_network(
    torch: Any,
    build: Callable[[], Any],
    *,
    name: str,
    data: RunData,
    store: ImageStore,
    fold: int | None,
    device: str,
    max_epochs: int,
    seed: int,
    recipe: SegmentationRecipe,
    progress: Callable[[float], None],
    check_cancelled: Callable[[], None],
) -> RunResult:
    """Trains one network for up to ``max_epochs``, with early stopping when the run has
    validation images (the weights of the best epoch are kept); without them, all the epochs
    and the last weights. ``seed`` drives initialisation, data order, augmentation and dropout."""
    if not data.train_ids:
        raise ValueError("no training images")
    seeds = np.random.SeedSequence(seed).generate_state(3, dtype=np.uint64)
    order_generator = np.random.default_rng(int(seeds[0]))
    augment_generator = torch.Generator().manual_seed(int(seeds[1]) & 0x7FFF_FFFF_FFFF_FFFF)

    with _seeded_global_rng(torch, int(seeds[2]) & 0x7FFF_FFFF_FFFF_FFFF, device):
        network = build()
        # Default memory layout, not channels_last: with this PyTorch/cuDNN build the fp16
        # batch-norm kernels are 2-4x slower in channels_last (measured: U-Net++ 1286 vs 363 ms
        # per step, SegFormer 343 vs 145 ms at batch 8, 512x512).
        network = network.to(device=device)
        optimizer = torch.optim.AdamW(
            network.parameters(), lr=recipe.learning_rate, weight_decay=recipe.weight_decay
        )
        steps_per_epoch = max(1, math.ceil(epoch_length(data, recipe) / recipe.batch_size))
        total_steps = steps_per_epoch * max_epochs
        scheduler = torch.optim.lr_scheduler.LambdaLR(
            optimizer, lambda step: learning_rate_factor(step, total_steps, recipe)
        )
        use_amp = device == "cuda"
        scaler = torch.amp.GradScaler("cuda", enabled=use_amp)
        early_stopping = len(data.validation_ids) > 0
        best: tuple[float, float] | None = None
        best_epoch = max_epochs
        best_state: dict[str, Any] | None = None
        lowest_loss = math.inf
        stale = 0
        try:
            for epoch in range(max_epochs):
                network.train()
                members = epoch_order(data, recipe, order_generator)
                batches = [members[i : i + recipe.batch_size] for i in range(0, len(members), recipe.batch_size)]
                for index, batch_ids in enumerate(batches):
                    check_cancelled()
                    images = store.images(batch_ids, PURPOSE_SEGMENTATION_TRAIN, name, fold)
                    targets = store.targets(batch_ids, PURPOSE_SEGMENTATION_TRAIN, name, fold)
                    x, y = augment(torch, images, targets, augment_generator, device)
                    x = normalize(torch, x, IMAGENET_MEAN, IMAGENET_STD, device)
                    del images, targets
                    optimizer.zero_grad(set_to_none=True)
                    with torch.autocast(device_type="cuda", dtype=torch.float16, enabled=use_amp):
                        logits = network(x)
                    loss = segmentation_loss(
                        torch, logits.float(), y, recipe.dice_weight, recipe.dice_present_only
                    )
                    scaler.scale(loss).backward()
                    scaler.unscale_(optimizer)
                    torch.nn.utils.clip_grad_norm_(network.parameters(), recipe.gradient_clip)
                    scaler.step(optimizer)
                    scaler.update()
                    with warnings.catch_warnings():
                        # A step the scaler skipped (inf gradients, normal in the first fp16
                        # steps) makes PyTorch warn about the order; the schedule is by step anyway.
                        warnings.filterwarnings("ignore", message="Detected call of `lr_scheduler.step")
                        scheduler.step()
                    del x, y, logits, loss
                    progress((epoch + (index + 1) / len(batches)) / max_epochs)
                if early_stopping:
                    dice, validation_loss = _validate(torch, network, data.validation_ids, store, name, fold, device, recipe)
                    score = (dice, -validation_loss)
                    learning = validation_loss < lowest_loss - _LOSS_IMPROVEMENT
                    if learning:
                        lowest_loss = validation_loss
                    if best is None or _better(score, best):
                        best = score
                        best_epoch = epoch + 1
                        best_state = {k: v.detach().to("cpu", copy=True) for k, v in network.state_dict().items()}
                        stale = 0
                    elif learning:
                        # The Dice has not moved, but the network is still learning: a decoder
                        # that starts from nothing first learns "no defect anywhere" and finds
                        # the defects only later. Stopping here kept a network that found nothing.
                        stale = 0
                    else:
                        stale += 1
                        if epoch + 1 >= recipe.min_epochs and stale >= recipe.patience:
                            break
            if early_stopping and best_state is not None:
                network.load_state_dict(best_state)
            else:
                best_epoch = max_epochs
        finally:
            del optimizer, scheduler, scaler, best_state
    progress(1.0)
    network.eval()
    return RunResult(network, best_epoch)


def _better(score: tuple[float, float], best: tuple[float, float]) -> bool:
    if score[0] > best[0] + _IMPROVEMENT:
        return True
    return abs(score[0] - best[0]) <= _IMPROVEMENT and score[1] > best[1]


def segmentation_loss(
    torch: Any, logits: Any, targets: Any, dice_weight: float, present_only: bool = False
) -> Any:
    """Cross-entropy (ignoring IGNORE_INDEX) + (1 - mean Dice of the defect channels), Dice
    summed over the whole batch so a batch of OK pictures still penalises false defects.

    With ``present_only`` the mean runs over the defect classes that occur in the batch's
    targets; a batch with none of them has only the cross-entropy term (see
    ``SegmentationRecipe.dice_present_only``)."""
    functional = torch.nn.functional
    cross_entropy = functional.cross_entropy(logits, targets, ignore_index=IGNORE_INDEX)
    channels = logits.shape[1]
    if dice_weight <= 0 or channels < 2:
        return cross_entropy
    valid = (targets != IGNORE_INDEX).unsqueeze(1).float()
    clean = torch.where(targets == IGNORE_INDEX, torch.zeros_like(targets), targets)
    one_hot = functional.one_hot(clean, channels).permute(0, 3, 1, 2).float()
    probabilities = torch.softmax(logits, dim=1)
    dims = (0, 2, 3)
    intersection = (probabilities * one_hot * valid).sum(dim=dims)[1:]
    denominator = ((probabilities + one_hot) * valid).sum(dim=dims)[1:]
    dice = (2.0 * intersection + 1.0) / (denominator + 1.0)
    if present_only:
        present = (one_hot * valid).sum(dim=dims)[1:] > 0
        if not bool(present.any()):
            return cross_entropy
        dice = dice[present]
    return cross_entropy + dice_weight * (1.0 - dice.mean())


def _validate(
    torch: Any,
    network: Any,
    ids: Sequence[int],
    store: ImageStore,
    name: str,
    fold: int | None,
    device: str,
    recipe: SegmentationRecipe,
) -> tuple[float, float]:
    """Defect Dice over all validation pixels (defect = any active type, predicted = most
    probable class is not background) and the mean loss."""
    network.eval()
    true_positive = false_positive = false_negative = 0
    losses: list[float] = []
    with torch.inference_mode():
        for start in range(0, len(ids), PREDICT_BATCH):
            batch_ids = list(ids[start : start + PREDICT_BATCH])
            images = store.images(batch_ids, PURPOSE_SEGMENTATION_VALIDATION, name, fold)
            targets = torch.from_numpy(store.targets(batch_ids, PURPOSE_SEGMENTATION_VALIDATION, name, fold)).to(device).long()
            logits = _forward(torch, network, to_input(torch, images, device, IMAGENET_MEAN, IMAGENET_STD), device)
            loss = segmentation_loss(torch, logits, targets, recipe.dice_weight, recipe.dice_present_only)
            losses.append(float(loss) * len(batch_ids))
            predicted = logits.max(dim=1).indices != 0
            truth = (targets != 0) & (targets != IGNORE_INDEX)
            known = targets != IGNORE_INDEX
            true_positive += int((predicted & truth).sum())
            false_positive += int((predicted & ~truth & known).sum())
            false_negative += int((~predicted & truth).sum())
            del images, targets, logits, predicted, truth, known
    denominator = 2 * true_positive + false_positive + false_negative
    dice = 1.0 if denominator == 0 else 2 * true_positive / denominator
    return dice, sum(losses) / max(1, len(ids))


def _forward(torch: Any, network: Any, x: Any, device: str) -> Any:
    """Float32 logits; mixed precision on CUDA."""
    with torch.autocast(device_type="cuda", dtype=torch.float16, enabled=device == "cuda"):
        logits = network(x)
    return logits.float()


def predict_probabilities(
    torch: Any,
    network: Any,
    images: npt.NDArray[np.uint8],
    device: str,
    mean: Sequence[float] = IMAGENET_MEAN,
    std: Sequence[float] = IMAGENET_STD,
) -> Any:
    """Softmax probabilities, float32 (N, C, H, W) on the device."""
    with torch.inference_mode():
        logits = _forward(torch, network, to_input(torch, images, device, mean, std), device)
        return torch.softmax(logits, dim=1)


def probability_features(torch: Any, probabilities: Any) -> npt.NDArray[np.float64]:
    """The meta-model features of one network (meta.feature_names order), (N, 2 + 2T):
    largest defect probability and sqrt of the predicted defect area, then per active type
    its largest probability and sqrt of its predicted area."""
    with torch.inference_mode():
        n, channels = probabilities.shape[:2]
        pixels = probabilities.shape[2] * probabilities.shape[3]
        flat = probabilities.reshape(n, channels, pixels)
        winner = flat.max(dim=1).indices
        columns = [
            (1.0 - flat[:, 0, :]).amax(dim=1),
            torch.sqrt((winner != 0).float().mean(dim=1)),
        ]
        for channel in range(1, channels):
            columns.append(flat[:, channel, :].amax(dim=1))
            columns.append(torch.sqrt((winner == channel).float().mean(dim=1)))
        result = torch.stack(columns, dim=1).double().cpu().numpy()
    return np.clip(result, 0.0, 1.0)


def free_network(torch: Any, network: Any) -> None:
    """Drops the parameters of a network from the GPU (the caller drops its reference)."""
    with contextlib.suppress(Exception):
        network.to("cpu")


@contextlib.contextmanager
def _seeded_global_rng(torch: Any, seed: int, device: str) -> Iterator[None]:
    """Seeds the global generators (weight initialisation, dropout) for the run and restores
    them afterwards: the job thread is the only user of PyTorch while it runs."""
    devices = [torch.cuda.current_device()] if device == "cuda" else []
    with torch.random.fork_rng(devices=devices):
        torch.manual_seed(seed)
        yield
