# Your test code for Python.
#
# work(n, thread, threads) is called once per thread, in parallel (thread = 0 .. threads-1).
# Return an int; the app adds up the results of all threads into the run's checksum.
# Write the same logic in every language and the report confirms they all agree.
#
# Example: every thread sums (i * i) % 1000 over its own share of 0 .. n-1.


def work(n, thread, threads):
    start = n * thread // threads
    end = n * (thread + 1) // threads
    total = 0
    for i in range(start, end):
        total += (i * i) % 1000
    return total
