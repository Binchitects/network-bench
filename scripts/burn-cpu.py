"""A load with a known size for scripts/smoke-test.sh: keeps every logical CPU busy. Prints its process id first."""
import multiprocessing
import os


def spin():
    parent = os.getppid()
    while os.name == "nt" or os.getppid() == parent:  # end with the parent (Windows ends the whole tree by itself)
        for _ in range(100_000):
            pass


if __name__ == "__main__":
    print(os.getpid(), flush=True)
    workers = [multiprocessing.Process(target=spin, daemon=True) for _ in range(os.cpu_count() or 1)]
    for w in workers:
        w.start()
    for w in workers:
        w.join()
