package conexy.app;

import java.util.concurrent.CancellationException;
import java.util.concurrent.atomic.AtomicBoolean;

/** Scoped to one native dispatch. An OS action already committed cannot be undone. */
final class PhoneToolCancellation {
    private static final ThreadLocal<AtomicBoolean> current = new ThreadLocal<>();

    private PhoneToolCancellation() {}

    static void enter(AtomicBoolean signal) {
        current.set(signal);
    }

    static void leave() {
        current.remove();
    }

    static void checkpoint() {
        AtomicBoolean signal = current.get();
        if (signal != null && signal.get()) throw new CancellationException();
    }
}
